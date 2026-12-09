using System.Runtime.InteropServices;

namespace Strum;

/// <summary>Де панель задач і скільки місця вона займає (зокрема, коли вона автоматично ховається).</summary>
public static class Taskbar
{
    public enum Edge { Left = 0, Top = 1, Right = 2, Bottom = 3 }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public int Size;
        public IntPtr Hwnd;
        public uint CallbackMessage;
        public uint Edge;
        public Rect Rc;
        public IntPtr LParam;
    }

    [DllImport("shell32.dll")]
    private static extern IntPtr SHAppBarMessage(uint msg, ref AppBarData data);

    private const uint ABM_GETSTATE = 4, ABM_GETTASKBARPOS = 5;
    private const int ABS_AUTOHIDE = 1;

    /// <summary>
    /// Повертає вільну частину екрана і край, де стоїть панель задач.
    /// Якщо панель ховається автоматично, Windows не віднімає її від робочої області —
    /// тоді віднімаємо самі (щоб вікно не залазило під панель, коли вона виїжджає).
    /// </summary>
    public static (Rectangle Area, Edge Edge) FreeArea(Screen screen, int minThickness)
    {
        var area = screen.WorkingArea;
        var b = screen.Bounds;
        try
        {
            var data = new AppBarData { Size = Marshal.SizeOf<AppBarData>() };
            if (SHAppBarMessage(ABM_GETTASKBARPOS, ref data) == IntPtr.Zero) return (area, GuessEdge(screen));

            var tb = Rectangle.FromLTRB(data.Rc.Left, data.Rc.Top, data.Rc.Right, data.Rc.Bottom);
            var edge = (Edge)data.Edge;

            // Головна панель задач стоїть на іншому моніторі — орієнтуємось на робочу область цього.
            if (!tb.IntersectsWith(b)) return (area, GuessEdge(screen));

            var state = new AppBarData { Size = Marshal.SizeOf<AppBarData>() };
            bool autoHide = ((long)SHAppBarMessage(ABM_GETSTATE, ref state) & ABS_AUTOHIDE) != 0;
            if (!autoHide) return (area, edge);

            int thick = edge is Edge.Top or Edge.Bottom ? tb.Height : tb.Width;
            thick = Math.Max(thick, minThickness);
            area = edge switch
            {
                Edge.Bottom => Rectangle.FromLTRB(area.Left, area.Top, area.Right, Math.Min(area.Bottom, b.Bottom - thick)),
                Edge.Top => Rectangle.FromLTRB(area.Left, Math.Max(area.Top, b.Top + thick), area.Right, area.Bottom),
                Edge.Left => Rectangle.FromLTRB(Math.Max(area.Left, b.Left + thick), area.Top, area.Right, area.Bottom),
                _ => Rectangle.FromLTRB(area.Left, area.Top, Math.Min(area.Right, b.Right - thick), area.Bottom),
            };
            return (area, edge);
        }
        catch
        {
            return (area, GuessEdge(screen));
        }
    }

    private static Edge GuessEdge(Screen s)
    {
        var wa = s.WorkingArea; var b = s.Bounds;
        if (wa.Top > b.Top) return Edge.Top;
        if (wa.Left > b.Left) return Edge.Left;
        if (wa.Right < b.Right) return Edge.Right;
        return Edge.Bottom;
    }
}
