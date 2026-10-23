using System;
using System.Collections.Generic;

namespace PhoneTouchBridge
{
    // Turns STP1 frames into Windows touch injection. Must be used from a single thread.
    internal sealed class TouchInjector
    {
        private readonly int maxContacts;
        private readonly Dictionary<byte, ActiveContact> active = new Dictionary<byte, ActiveContact>();
        private readonly bool[] slots;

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

            // A repeated DOWN would make InjectTouchInput reject the whole frame, so reset
            // before reusing that id (e.g. after a system gesture desynchronized both sides).
            if (frame.Type == FrameType.Down && active.ContainsKey(frame.ChangedId))
                CancelAll();

            // Fingers already touching when the connection or focus came back: synthesize a
            // DOWN for contacts first observed in MOVE/HEARTBEAT.
            if (frame.Type == FrameType.Move || frame.Type == FrameType.Heartbeat)
            {
                for (int i = 0; i < frame.Contacts.Length; i++)
                {
                    Contact contact = frame.Contacts[i];
                    if (!active.ContainsKey(contact.Id))
                    {
                        active.Add(contact.Id, new ActiveContact(AllocateSlot()));
                        UpdatePositions(frame, map);
                        InjectFrame(contact.Id, Native.POINTER_FLAG_DOWN);
                    }
                }
            }

            if (frame.Type == FrameType.Down && !active.ContainsKey(frame.ChangedId))
            {
                Contact source;
                if (!frame.TryFind(frame.ChangedId, out source))
                    throw new System.IO.InvalidDataException("Changed pointer is missing from frame: " + frame.ChangedId);
                active.Add(frame.ChangedId, new ActiveContact(AllocateSlot()));
            }

            UpdatePositions(frame, map);

            if (frame.Type == FrameType.Up)
            {
                // Windows requires UP at the exact location of the previous UPDATE.
                InjectFrame(255, Native.POINTER_FLAG_UPDATE);
                InjectUp(frame.ChangedId);
            }
            else if (frame.Type == FrameType.Down)
            {
                InjectFrame(frame.ChangedId, Native.POINTER_FLAG_DOWN);
            }
            else
            {
                InjectFrame(255, Native.POINTER_FLAG_UPDATE);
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

        private void UpdatePositions(TouchFrame frame, MapResult map)
        {
            for (int i = 0; i < frame.Contacts.Length; i++)
            {
                Contact contact = frame.Contacts[i];
                ActiveContact value;
                if (active.TryGetValue(contact.Id, out value))
                {
                    value.Point = map.MapJoined(contact.X, contact.Y);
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

        private static void Inject(Native.POINTER_TOUCH_INFO[] contacts)
        {
            if (!Native.InjectTouchInput((uint)contacts.Length, contacts))
                throw Native.LastError("InjectTouchInput");
        }

        private sealed class ActiveContact
        {
            public readonly int Slot;
            public Native.POINT Point;
            public float Pressure;
            public bool HasPoint;
            public ActiveContact(int slot) { Slot = slot; }
        }
    }
}
