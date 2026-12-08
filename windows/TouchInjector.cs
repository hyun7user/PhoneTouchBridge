using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace PhoneTouchBridge
{
    // Turns STP1 frames into Windows touch injection. Must be used from a single thread.
    internal sealed class TouchInjector
    {
        // While a finger moves the phone sends frames at its touch sampling rate (up to 240 Hz)
        // and heartbeats every 8 ms. Injecting all of them floods Windows and the emulator, so
        // position-only frames are injected at most this often. DOWN/UP are never delayed by it.
        private const double MoveIntervalMs = 8;
        private const double HeartbeatIntervalMs = 33;
        // Emulators read touch state about once per display frame, so a tap shorter than that
        // can vanish while another finger keeps updating. Hold the contact at least this long.
        private const double MinTapMs = 40;

        private readonly int maxContacts;
        private readonly Dictionary<byte, ActiveContact> active = new Dictionary<byte, ActiveContact>();
        private readonly bool[] slots;
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private double lastInjectMs = -1000;
        // A position changed since the last injection.
        private bool dirty;

        public TouchInjector(int maxContacts)
        {
            this.maxContacts = maxContacts;
            slots = new bool[maxContacts + 1];
            Initialize();
        }

        public int ActiveCount
        {
            get { return active.Count; }
        }

        public void Initialize()
        {
            if (!Native.InitializeTouchInjection((uint)maxContacts, Native.TOUCH_FEEDBACK_NONE))
                throw Native.LastError("InitializeTouchInjection");
        }

        public void Apply(TouchFrame frame, MapResult map)
        {
            if (frame.Type == FrameType.Cancel)
            {
                CancelAll();
                return;
            }

            FlushPendingUps(frame);

            // A repeated DOWN would make InjectTouchInput reject the whole frame, so reset
            // before reusing that id (e.g. after a system gesture desynchronized both sides).
            if (frame.Type == FrameType.Down && active.ContainsKey(frame.ChangedId))
                CancelAll();

            // Fingers already touching when the connection or focus came back: synthesize a
            // DOWN for contacts first observed in MOVE/HEARTBEAT.
            bool synthesized = false;
            if (frame.Type == FrameType.Move || frame.Type == FrameType.Heartbeat)
            {
                for (int i = 0; i < frame.Contacts.Length; i++)
                {
                    Contact contact = frame.Contacts[i];
                    if (!active.ContainsKey(contact.Id))
                    {
                        active.Add(contact.Id, new ActiveContact(AllocateSlot(), Now));
                        UpdatePositions(frame, map);
                        InjectFrame(contact.Id, Native.POINTER_FLAG_DOWN);
                        synthesized = true;
                    }
                }
            }

            if (frame.Type == FrameType.Down && !active.ContainsKey(frame.ChangedId))
            {
                Contact source;
                if (!frame.TryFind(frame.ChangedId, out source))
                    throw new System.IO.InvalidDataException("Changed pointer is missing from frame: " + frame.ChangedId);
                active.Add(frame.ChangedId, new ActiveContact(AllocateSlot(), Now));
            }

            UpdatePositions(frame, map);

            if (frame.Type == FrameType.Up)
            {
                ActiveContact ending;
                if (!active.TryGetValue(frame.ChangedId, out ending)) return;
                // Windows requires UP at the exact location of the previous UPDATE.
                InjectFrame(255, Native.POINTER_FLAG_UPDATE);
                if (Now - ending.DownMs < MinTapMs) ending.PendingUp = true;
                else InjectUp(frame.ChangedId);
                // With no finger left on the phone the next frame can be 500 ms away, so finish
                // every held tap here (at most MinTapMs).
                while (active.Count > 0 && !HasLiveContacts())
                {
                    Thread.Sleep(1);
                    FlushPendingUps(null);
                }
            }
            else if (frame.Type == FrameType.Down)
            {
                InjectFrame(frame.ChangedId, Native.POINTER_FLAG_DOWN);
            }
            else if (!synthesized)
            {
                double interval = dirty ? MoveIntervalMs : HeartbeatIntervalMs;
                if (Now - lastInjectMs >= interval) InjectFrame(255, Native.POINTER_FLAG_UPDATE);
            }
        }

        // After Windows rejected a frame: start a fresh injection context and put the fingers
        // of that frame down again, so a press that arrived in the rejected frame is not lost.
        public void Recover(TouchFrame frame, MapResult map)
        {
            CancelAll();
            Initialize();
            if (frame.Type == FrameType.Cancel) return;
            for (int i = 0; i < frame.Contacts.Length; i++)
            {
                Contact contact = frame.Contacts[i];
                if (frame.Type == FrameType.Up && contact.Id == frame.ChangedId) continue;
                if (!active.ContainsKey(contact.Id))
                    active.Add(contact.Id, new ActiveContact(AllocateSlot(), Now));
            }
            UpdatePositions(frame, map);
            List<Native.POINTER_TOUCH_INFO> contacts = new List<Native.POINTER_TOUCH_INFO>();
            foreach (ActiveContact value in active.Values)
                if (value.HasPoint) contacts.Add(BuildInfo(value, Native.POINTER_FLAG_DOWN, false));
            try
            {
                if (contacts.Count > 0) Inject(contacts.ToArray());
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // Still rejected: the next MOVE/HEARTBEAT synthesizes the DOWNs again.
                Forget();
                throw;
            }
        }

        public void CancelAll()
        {
            if (active.Count == 0) return;
            List<Native.POINTER_TOUCH_INFO> contacts = new List<Native.POINTER_TOUCH_INFO>();
            foreach (ActiveContact value in active.Values)
                contacts.Add(BuildInfo(value, Native.POINTER_FLAG_UP, true));
            try { Inject(contacts.ToArray()); }
            catch { }
            Forget();
        }

        // Drops local state without injecting; used after Windows rejected a frame.
        public void Forget()
        {
            active.Clear();
            Array.Clear(slots, 0, slots.Length);
        }

        private double Now
        {
            get { return clock.Elapsed.TotalMilliseconds; }
        }

        private bool HasLiveContacts()
        {
            foreach (ActiveContact value in active.Values)
                if (!value.PendingUp) return true;
            return false;
        }

        // Lifts held short taps once they lasted long enough, or right away when the phone
        // reuses the pointer id (frame may be null).
        private void FlushPendingUps(TouchFrame frame)
        {
            List<byte> due = null;
            foreach (KeyValuePair<byte, ActiveContact> pair in active)
            {
                if (!pair.Value.PendingUp) continue;
                Contact unused;
                bool reused = frame != null && (frame.ChangedId == pair.Key || frame.TryFind(pair.Key, out unused));
                if (reused || Now - pair.Value.DownMs >= MinTapMs)
                {
                    if (due == null) due = new List<byte>();
                    due.Add(pair.Key);
                }
            }
            if (due == null) return;
            foreach (byte id in due) InjectUp(id);
        }

        private void UpdatePositions(TouchFrame frame, MapResult map)
        {
            for (int i = 0; i < frame.Contacts.Length; i++)
            {
                Contact contact = frame.Contacts[i];
                ActiveContact value;
                if (active.TryGetValue(contact.Id, out value) && !value.PendingUp)
                {
                    Native.POINT point = map.MapJoined(contact.X, contact.Y);
                    if (!value.HasPoint || point.X != value.Point.X || point.Y != value.Point.Y) dirty = true;
                    value.Point = point;
                    value.Pressure = contact.Pressure;
                    value.HasPoint = true;
                }
            }
        }

        private int AllocateSlot()
        {
            for (int i = 1; i < slots.Length; i++)
            {
                if (!slots[i])
                {
                    slots[i] = true;
                    return i;
                }
            }
            throw new InvalidOperationException("Maximum simultaneous contact count exceeded.");
        }

        private void InjectFrame(byte changedId, uint changedFlag)
        {
            List<Native.POINTER_TOUCH_INFO> contacts = new List<Native.POINTER_TOUCH_INFO>();
            foreach (KeyValuePair<byte, ActiveContact> pair in active)
            {
                if (!pair.Value.HasPoint) continue;
                uint state = pair.Key == changedId ? changedFlag : Native.POINTER_FLAG_UPDATE;
                contacts.Add(BuildInfo(pair.Value, state, false));
            }
            if (contacts.Count > 0) Inject(contacts.ToArray());
        }

        private void InjectUp(byte id)
        {
            ActiveContact ending;
            if (!active.TryGetValue(id, out ending)) return;
            List<Native.POINTER_TOUCH_INFO> contacts = new List<Native.POINTER_TOUCH_INFO>();
            foreach (KeyValuePair<byte, ActiveContact> pair in active)
            {
                if (!pair.Value.HasPoint) continue;
                uint state = pair.Key == id ? Native.POINTER_FLAG_UP : Native.POINTER_FLAG_UPDATE;
                contacts.Add(BuildInfo(pair.Value, state, false));
            }
            if (contacts.Count > 0) Inject(contacts.ToArray());
            active.Remove(id);
            slots[ending.Slot] = false;
        }

        private static Native.POINTER_TOUCH_INFO BuildInfo(ActiveContact value, uint state, bool canceled)
        {
            Native.POINT point = value.Point;
            uint flags;
            if (state == Native.POINTER_FLAG_DOWN)
                flags = Native.POINTER_FLAG_DOWN | Native.POINTER_FLAG_INRANGE | Native.POINTER_FLAG_INCONTACT;
            else if (state == Native.POINTER_FLAG_UPDATE)
                flags = Native.POINTER_FLAG_UPDATE | Native.POINTER_FLAG_INRANGE | Native.POINTER_FLAG_INCONTACT;
            else
                flags = Native.POINTER_FLAG_UP;
            if (canceled) flags |= Native.POINTER_FLAG_CANCELED;

            const int radius = 2;
            Native.POINTER_TOUCH_INFO result = new Native.POINTER_TOUCH_INFO();
            result.pointerInfo.pointerType = Native.PT_TOUCH;
            result.pointerInfo.pointerId = (uint)value.Slot;
            result.pointerInfo.pointerFlags = flags;
            result.pointerInfo.ptPixelLocation = point;
            result.touchMask = Native.TOUCH_MASK_CONTACTAREA | Native.TOUCH_MASK_ORIENTATION | Native.TOUCH_MASK_PRESSURE;
            result.rcContact = new Native.RECT(point.X - radius, point.Y - radius, point.X + radius, point.Y + radius);
            result.orientation = 90;
            result.pressure = (uint)Math.Max(1, Math.Min(1024, (int)(value.Pressure * 1024f)));
            return result;
        }

        private void Inject(Native.POINTER_TOUCH_INFO[] contacts)
        {
            if (!Native.InjectTouchInput((uint)contacts.Length, contacts))
                throw Native.LastError("InjectTouchInput");
            lastInjectMs = Now;
            dirty = false;
        }

        private sealed class ActiveContact
        {
            public readonly int Slot;
            public readonly double DownMs;
            public Native.POINT Point;
            public float Pressure;
            public bool HasPoint;
            // Phone already lifted this finger; Windows gets the UP once MinTapMs has passed.
            public bool PendingUp;
            public ActiveContact(int slot, double downMs) { Slot = slot; DownMs = downMs; }
        }
    }
}
