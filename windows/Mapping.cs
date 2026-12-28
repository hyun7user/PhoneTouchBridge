using System;
using System.Collections.Generic;

namespace PhoneTouchBridge
{
    internal enum AspectMode
    {
        // Phone fills the target area; the image is stretched when the ratios differ.
        Stretch = 0,
        // Keep the phone ratio by using a centered part of the target area.
        FitTarget = 1,
        // Keep the phone ratio by using a centered part of the phone; touches that start
        // outside it are ignored.
        CropPhone = 2
    }

    // Immutable snapshot of the user's mapping choices; replaced as a whole when edited.
    internal sealed class MappingSettings
    {
        public bool AutoRenderArea = true;
        public double MarginLeft;
        public double MarginTop;
        public double MarginRight;
        public double MarginBottom;
        public AspectMode Mode = AspectMode.Stretch;
        // Landscape width / height of the phone touch surface.
        public double PhoneAspect = 20.0 / 9.0;
        // Vertical band on the phone that ignores touches; the parts on both sides are joined.
        public bool BandEnabled;
        public double BandCenter = 50; // percent of phone width
        public double BandWidth = 20;  // percent of phone width
        public const double MaxBandWidth = 80;

        public MappingSettings Clone()
        {
            return (MappingSettings)MemberwiseClone();
        }
    }

    internal sealed class MapResult
    {
        public IntPtr TopLevel;
        // Window whose client area is Base (render child or the top-level window).
        public IntPtr Surface;
        // Area the emulator window offers (render child or client area), screen pixels.
        public Native.RECT Base;
        // Area that receives touches, screen pixels.
        public Native.RECT Target;
        // Part of the phone surface that is used, normalized 0..1.
        public double PhoneX;
        public double PhoneY = 0;
        public double PhoneW = 1;
        public double PhoneH = 1;
        // Ignored vertical band of the raw phone surface, normalized; empty when start == end.
        public double BandStart;
        public double BandEnd;

        public bool UsesWholePhone
        {
            get { return PhoneX <= 0 && PhoneY <= 0 && PhoneW >= 1 && PhoneH >= 1 && BandEnd <= BandStart; }
        }

        public bool HasBand
        {
            get { return BandEnd > BandStart; }
        }

        public bool IsInsidePhoneArea(float x, float y)
        {
            if (HasBand && x > BandStart && x < BandEnd) return false;
            double bx = RemoveBand(x);
            return bx >= PhoneX && bx <= PhoneX + PhoneW && y >= PhoneY && y <= PhoneY + PhoneH;
        }

        // Raw phone x -> x on the phone with the band cut out and both sides joined.
        // A finger that slid into the band stays at the band edge.
        public double RemoveBand(double x)
        {
            double width = BandEnd - BandStart;
            if (width <= 0) return x;
            if (x <= BandStart) return x / (1 - width);
            if (x >= BandEnd) return (x - width) / (1 - width);
            return BandStart / (1 - width);
        }

        // Raw phone x -> joined x using the formula of the side the finger started on, so a drag
        // that crosses the band keeps moving instead of stopping at the band edge.
        public double JoinFromSide(double x, bool startedRight)
        {
            double width = BandEnd - BandStart;
            if (width <= 0) return x;
            return startedRight ? (x - width) / (1 - width) : x / (1 - width);
        }

        // Where the two joined phone parts meet, as a screen x (for the overlay).
        public int SeamScreenX
        {
            get
            {
                double nx = Clamp01((RemoveBand(BandStart) - PhoneX) / PhoneW);
                return Target.Left + (int)Math.Round(nx * Math.Max(0, Target.Right - Target.Left - 1));
            }
        }

        // Raw normalized phone coordinate -> screen pixel.
        public Native.POINT Map(float x, float y)
        {
            return MapJoined(RemoveBand(x), y);
        }

        // Phone coordinate with the band already removed (PhoneAreaFilter output) -> screen pixel.
        public Native.POINT MapJoined(double x, float y)
        {
            if (Double.IsNaN(x) || Double.IsInfinity(x) || Single.IsNaN(y) || Single.IsInfinity(y))
                throw new System.IO.InvalidDataException("Contact coordinate is not finite.");
            double nx = Clamp01((x - PhoneX) / PhoneW);
            double ny = Clamp01((y - PhoneY) / PhoneH);
            int width = Target.Right - Target.Left;
            int height = Target.Bottom - Target.Top;
            return new Native.POINT
            {
                X = Target.Left + (int)Math.Round(nx * Math.Max(0, width - 1)),
                Y = Target.Top + (int)Math.Round(ny * Math.Max(0, height - 1))
            };
        }

        private static double Clamp01(double value)
        {
            return Math.Max(0.0, Math.Min(1.0, value));
        }
    }

    internal static class AreaLayout
    {
        public const double MaxMarginTotal = 90.0;

        // Pure layout math so it can be self-tested without real windows.
        public static MapResult Compute(Native.RECT baseRect, MappingSettings settings)
        {
            double width = baseRect.Right - baseRect.Left;
            double height = baseRect.Bottom - baseRect.Top;
            double left = Clamp(settings.MarginLeft, 0, MaxMarginTotal);
            double right = Clamp(settings.MarginRight, 0, MaxMarginTotal - left);
            double top = Clamp(settings.MarginTop, 0, MaxMarginTotal);
            double bottom = Clamp(settings.MarginBottom, 0, MaxMarginTotal - top);

            double x0 = baseRect.Left + width * left / 100.0;
            double x1 = baseRect.Right - width * right / 100.0;
            double y0 = baseRect.Top + height * top / 100.0;
            double y1 = baseRect.Bottom - height * bottom / 100.0;

            MapResult result = new MapResult();
            result.Base = baseRect;

            double phoneAspect = settings.PhoneAspect;
            if (Double.IsNaN(phoneAspect) || phoneAspect <= 0) phoneAspect = 20.0 / 9.0;
            GetBand(settings, out result.BandStart, out result.BandEnd);
            // The joined phone surface is narrower than the physical one.
            phoneAspect *= 1 - (result.BandEnd - result.BandStart);
            double areaWidth = x1 - x0;
            double areaHeight = y1 - y0;
            double areaAspect = areaWidth / Math.Max(1.0, areaHeight);

            if (settings.Mode == AspectMode.FitTarget)
            {
                if (phoneAspect > areaAspect)
                {
                    double used = areaWidth / phoneAspect;
                    y0 += (areaHeight - used) / 2;
                    y1 = y0 + used;
                }
                else
                {
                    double used = areaHeight * phoneAspect;
                    x0 += (areaWidth - used) / 2;
                    x1 = x0 + used;
                }
            }
            else if (settings.Mode == AspectMode.CropPhone)
            {
                if (phoneAspect > areaAspect)
                {
                    result.PhoneW = areaAspect / phoneAspect;
                    result.PhoneX = (1 - result.PhoneW) / 2;
                }
                else
                {
                    result.PhoneH = phoneAspect / areaAspect;
                    result.PhoneY = (1 - result.PhoneH) / 2;
                }
            }

            result.Target = new Native.RECT(
                (int)Math.Round(x0), (int)Math.Round(y0),
                Math.Max((int)Math.Round(x0) + 1, (int)Math.Round(x1)),
                Math.Max((int)Math.Round(y0) + 1, (int)Math.Round(y1)));
            return result;
        }

        // Ignored band on the raw phone surface, normalized; start == end when disabled.
        public static void GetBand(MappingSettings settings, out double start, out double end)
        {
            start = end = 0;
            if (!settings.BandEnabled) return;
            double bandWidth = Clamp(settings.BandWidth, 0, MappingSettings.MaxBandWidth) / 100.0;
            double center = Clamp(settings.BandCenter, 0, 100) / 100.0;
            start = Math.Max(0, center - bandWidth / 2);
            end = Math.Min(1, center + bandWidth / 2);
        }

        private static double Clamp(double value, double min, double max)
        {
            if (Double.IsNaN(value)) return min;
            return Math.Max(min, Math.Min(max, value));
        }
    }

    // Finds the area of a window to map onto. Not thread-safe: one instance per thread.
    internal sealed class WindowMapper
    {
        private IntPtr cachedTop;
        private IntPtr cachedSurface;
        private int lastSearch;

        public MapResult Compute(IntPtr topLevel, MappingSettings settings)
        {
            if (topLevel == IntPtr.Zero || !Native.IsWindow(topLevel) || Native.IsIconic(topLevel)) return null;
            IntPtr surface = topLevel;
            if (settings.AutoRenderArea)
            {
                if (cachedTop != topLevel || !Native.IsWindow(cachedSurface) ||
                    (cachedSurface == topLevel && unchecked((uint)(Environment.TickCount - lastSearch)) >= 250))
                {
                    lastSearch = Environment.TickCount;
                    cachedTop = topLevel;
                    cachedSurface = FindRenderSurface(topLevel);
                }
                surface = cachedSurface;
            }
            Native.RECT baseRect;
            if (!Native.TryGetClientScreenRect(surface, out baseRect))
            {
                cachedTop = IntPtr.Zero;
                if (surface == topLevel || !Native.TryGetClientScreenRect(topLevel, out baseRect)) return null;
                surface = topLevel;
            }
            MapResult result = AreaLayout.Compute(baseRect, settings);
            result.TopLevel = topLevel;
            result.Surface = surface;
            return result;
        }

        // Emulators such as MuMu draw a title bar or toolbar inside the top-level client area
        // and the Android screen in a child window. Use the smallest visible child that still
        // covers at least 40% of the window; fall back to the whole client area.
        public static IntPtr FindRenderSurface(IntPtr topLevel)
        {
            Native.RECT outer;
            if (!Native.GetClientRect(topLevel, out outer)) return topLevel;
            long outerArea = (long)(outer.Right - outer.Left) * (outer.Bottom - outer.Top);
            if (outerArea <= 0) return topLevel;

            IntPtr best = topLevel;
            long bestArea = outerArea;
            Native.EnumChildWindows(topLevel, delegate(IntPtr child, IntPtr state)
            {
                Native.RECT rect;
                if (!Native.IsWindowVisible(child) || !Native.GetClientRect(child, out rect)) return true;
                long area = (long)(rect.Right - rect.Left) * (rect.Bottom - rect.Top);
                if (area * 10 >= outerArea * 4 && area < bestArea)
                {
                    best = child;
                    bestArea = area;
                }
                return true;
            }, IntPtr.Zero);
            return best;
        }
    }

    // Drops pointers that start outside the used phone area (in the band, or outside the
    // CropPhone area), converts the rest to joined coordinates and keeps the DOWN/UP sequence
    // consistent. Each pointer keeps the formula of the band side it started on.
    internal sealed class PhoneAreaFilter
    {
        private readonly HashSet<byte> ignored = new HashSet<byte>();
        // Pointers seen so far -> started right of the band.
        private readonly Dictionary<byte, bool> startedRight = new Dictionary<byte, bool>();

        public void Reset()
        {
            ignored.Clear();
            startedRight.Clear();
        }

        public bool IsIgnored(byte id)
        {
            return ignored.Contains(id);
        }

        public TouchFrame Process(TouchFrame frame, MapResult map)
        {
            if (frame.Type == FrameType.Cancel)
            {
                Reset();
                return frame;
            }

            List<Contact> kept = new List<Contact>(frame.Contacts.Length);
            for (int i = 0; i < frame.Contacts.Length; i++)
            {
                Contact contact = frame.Contacts[i];
                bool right;
                if (!startedRight.TryGetValue(contact.Id, out right))
                {
                    // Decide once per pointer, when it is first seen.
                    right = map.HasBand && contact.X >= map.BandEnd;
                    startedRight[contact.Id] = right;
                    if (!map.IsInsidePhoneArea(contact.X, contact.Y)) ignored.Add(contact.Id);
                }
                if (ignored.Contains(contact.Id)) continue;
                contact.X = (float)map.JoinFromSide(contact.X, right);
                kept.Add(contact);
            }

            byte type = frame.Type;
            byte changed = frame.ChangedId;
            if ((type == FrameType.Down || type == FrameType.Up) && ignored.Contains(changed))
            {
                type = FrameType.Move;
                changed = 255;
            }
            if (frame.Type == FrameType.Up)
            {
                ignored.Remove(frame.ChangedId);
                startedRight.Remove(frame.ChangedId);
            }
            return new TouchFrame
            {
                Type = type,
                ChangedId = changed,
                Sequence = frame.Sequence,
                EventTimeNanos = frame.EventTimeNanos,
                Contacts = kept.ToArray()
            };
        }
    }
}
