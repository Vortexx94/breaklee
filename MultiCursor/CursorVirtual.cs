using System.Drawing.Drawing2D;

namespace MultiCursor;

/// <summary>
/// Flecha del usuario 2: ventana superpuesta, siempre encima, que no recibe clics ni foco.
/// La punta de la flecha está en la esquina superior izquierda de la ventana.
/// </summary>
internal sealed class CursorVirtual : Form
{
    private readonly Point[] _forma;

    public CursorVirtual()
    {
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.OrangeRed;
        Opacity = 0.9; // hace que WinForms cree la ventana como "layered"

        float e = Math.Max(1f, DeviceDpi / 96f) * 1.25f;
        Point P(float x, float y) => new((int)(x * e), (int)(y * e));
        _forma = new[] { P(0, 0), P(0, 20), P(5, 15), P(9, 23), P(12, 21), P(8, 14), P(15, 14) };
        Size = new Size((int)(16 * e), (int)(24 * e));

        using var camino = new GraphicsPath();
        camino.AddPolygon(_forma);
        Region = new Region(camino);
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Native.WS_EX_TRANSPARENT | Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pluma = new Pen(Color.White, 2f);
        e.Graphics.DrawPolygon(pluma, _forma);
    }

    public void Mover(int x, int y)
    {
        if (IsHandleCreated)
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, x, y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }
}
