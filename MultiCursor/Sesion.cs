using System.Runtime.InteropServices;

namespace MultiCursor;

/// <summary>
/// Sesión en modo Switched. Con los hooks bloqueando toda la entrada física:
///  - Usuario 1 (todo dispositivo no emparejado): su entrada se reinyecta tal cual con SendInput.
///  - Usuario 2: su mouse mueve un cursor virtual; al hacer clic toma prestado el cursor real,
///    hace el clic en su posición y lo devuelve a donde estaba el usuario 1.
///  - Teclados: todos se reinyectan a la ventana con foco (el clic del usuario 2 le da el foco).
/// Solo un usuario puede tener botones pulsados a la vez; los clics del otro se descartan.
/// </summary>
internal sealed class Sesion
{
    /// <summary>Marca en dwExtraInfo para reconocer nuestros propios eventos en Raw Input.</summary>
    public const uint Marca = 0x4D434D58;

    // (flag Raw Input abajo, flag arriba, MOUSEEVENTF abajo, MOUSEEVENTF arriba, mouseData)
    private static readonly (ushort Abajo, ushort Arriba, uint EvAbajo, uint EvArriba, uint Dato)[] Botones =
    {
        (0x0001, 0x0002, 0x0002, 0x0004, 0), // izquierdo
        (0x0004, 0x0008, 0x0008, 0x0010, 0), // derecho
        (0x0010, 0x0020, 0x0020, 0x0040, 0), // medio
        (0x0040, 0x0080, 0x0080, 0x0100, 1), // X1
        (0x0100, 0x0200, 0x0080, 0x0100, 2), // X2
    };

    private readonly CursorVirtual _cursor;
    private readonly Rectangle _virtual = SystemInformation.VirtualScreen;
    private readonly Rectangle[] _pantallas = Screen.AllScreens.Select(s => s.Bounds).ToArray();
    private readonly double _sensibilidad;

    private double _x, _y;          // posición del cursor virtual del usuario 2
    private int _botonesU1;         // botones cuyo "abajo" se inyectó (máscara por índice)
    private int _botonesU2;
    private bool _u2TieneCursor;    // el usuario 2 tiene prestado el cursor real
    private Native.POINT _posU1;    // dónde estaba (y sigue virtualmente) el usuario 1

    public long MouseReinyectados, TeclasReinyectadas, ClicsU2, Descartados, SinDispositivo;

    public Sesion(CursorVirtual cursor, double sensibilidad)
    {
        _cursor = cursor;
        _sensibilidad = sensibilidad;

        // El usuario 2 empieza en el centro de una pantalla distinta a la del cursor real, si la hay.
        Native.GetCursorPos(out var real);
        var inicio = _pantallas.FirstOrDefault(p => !p.Contains(real.X, real.Y), _pantallas[0]);
        _x = inicio.Left + inicio.Width / 2;
        _y = inicio.Top + inicio.Height / 2;
        _cursor.Mover((int)_x, (int)_y);
    }

    // ------------------------------------------------------------ Usuario 1

    public void MouseU1(in Native.RAWMOUSE m)
    {
        bool absoluto = (m.usFlags & Native.MOUSE_MOVE_ABSOLUTE) != 0;
        if (absoluto)
        {
            if (!_u2TieneCursor)
            {
                uint f = Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE;
                if ((m.usFlags & Native.MOUSE_VIRTUAL_DESKTOP) != 0) f |= Native.MOUSEEVENTF_VIRTUALDESK;
                Enviar(Mouse(m.lLastX, m.lLastY, f));
            }
        }
        else if (m.lLastX != 0 || m.lLastY != 0)
        {
            if (_u2TieneCursor)
            {
                // El cursor real está prestado: el usuario 1 se mueve "a ciegas" hasta que vuelva.
                _posU1.X = Math.Clamp(_posU1.X + m.lLastX, _virtual.Left, _virtual.Right - 1);
                _posU1.Y = Math.Clamp(_posU1.Y + m.lLastY, _virtual.Top, _virtual.Bottom - 1);
            }
            else
            {
                Enviar(Mouse(m.lLastX, m.lLastY, Native.MOUSEEVENTF_MOVE));
            }
        }

        for (int i = 0; i < Botones.Length; i++)
        {
            var b = Botones[i];
            if ((m.usButtonFlags & b.Abajo) != 0)
            {
                if (_u2TieneCursor) Descartados++;
                else { Enviar(Mouse(0, 0, b.EvAbajo, b.Dato)); _botonesU1 |= 1 << i; }
            }
            if ((m.usButtonFlags & b.Arriba) != 0 && (_botonesU1 & (1 << i)) != 0)
            {
                Enviar(Mouse(0, 0, b.EvArriba, b.Dato));
                _botonesU1 &= ~(1 << i);
            }
        }

        if (!_u2TieneCursor) EnviarRueda(m);
        MouseReinyectados++;
    }

    public void Tecla(in Native.RAWKEYBOARD k)
    {
        if (k.VKey == 0xFF) return; // teclas "falsas" que acompañan a Pausa, ImprPant, etc.

        bool arriba = (k.Flags & Native.RI_KEY_BREAK) != 0;
        bool e0 = (k.Flags & Native.RI_KEY_E0) != 0;
        bool e1 = (k.Flags & Native.RI_KEY_E1) != 0;

        var entrada = new Native.INPUT { type = Native.INPUT_KEYBOARD };
        entrada.u.ki.dwExtraInfo = Marca;
        entrada.u.ki.dwFlags = (arriba ? Native.KEYEVENTF_KEYUP : 0) | (e0 ? Native.KEYEVENTF_EXTENDEDKEY : 0);
        if (k.MakeCode != 0 && !e1)
        {
            entrada.u.ki.wScan = k.MakeCode;
            entrada.u.ki.dwFlags |= Native.KEYEVENTF_SCANCODE;
        }
        else
        {
            entrada.u.ki.wVk = k.VKey;
        }
        Enviar(entrada);
        TeclasReinyectadas++;
    }

    // ------------------------------------------------------------ Usuario 2

    public void MouseU2(in Native.RAWMOUSE m)
    {
        bool absoluto = (m.usFlags & Native.MOUSE_MOVE_ABSOLUTE) != 0;
        if (!absoluto && (m.lLastX != 0 || m.lLastY != 0))
        {
            MoverVirtual(m.lLastX * _sensibilidad, m.lLastY * _sensibilidad);
            _cursor.Mover((int)_x, (int)_y);
            if (_u2TieneCursor) Enviar(MoverA((int)_x, (int)_y)); // arrastre
        }

        for (int i = 0; i < Botones.Length; i++)
        {
            var b = Botones[i];
            if ((m.usButtonFlags & b.Abajo) != 0)
            {
                if (_botonesU1 != 0) { Descartados++; continue; }
                if (!_u2TieneCursor)
                {
                    Native.GetCursorPos(out _posU1);
                    _u2TieneCursor = true;
                }
                Enviar(MoverA((int)_x, (int)_y), Mouse(0, 0, b.EvAbajo, b.Dato));
                _botonesU2 |= 1 << i;
                ClicsU2++;
            }
            if ((m.usButtonFlags & b.Arriba) != 0 && (_botonesU2 & (1 << i)) != 0)
            {
                _botonesU2 &= ~(1 << i);
                if (_botonesU2 == 0)
                {
                    // Soltar y devolver el cursor en la misma tanda, para que quede en orden.
                    Enviar(Mouse(0, 0, b.EvArriba, b.Dato), MoverA(_posU1.X, _posU1.Y));
                    _u2TieneCursor = false;
                }
                else
                {
                    Enviar(Mouse(0, 0, b.EvArriba, b.Dato));
                }
            }
        }

        if ((m.usButtonFlags & (Native.RI_MOUSE_WHEEL | Native.RI_MOUSE_HWHEEL)) != 0 && _botonesU1 == 0)
        {
            if (_u2TieneCursor)
            {
                EnviarRueda(m);
            }
            else
            {
                Native.GetCursorPos(out var real);
                Enviar(MoverA((int)_x, (int)_y), Rueda(m), MoverA(real.X, real.Y));
            }
        }
    }

    /// <summary>Al terminar: soltar lo que el usuario 2 tenga pulsado y devolver el cursor.</summary>
    public void Terminar()
    {
        for (int i = 0; i < Botones.Length; i++)
            if ((_botonesU2 & (1 << i)) != 0)
                Enviar(Mouse(0, 0, Botones[i].EvArriba, Botones[i].Dato));
        _botonesU2 = 0;
        if (_u2TieneCursor)
        {
            Enviar(MoverA(_posU1.X, _posU1.Y));
            _u2TieneCursor = false;
        }
    }

    // ------------------------------------------------------------ Utilidades

    private void MoverVirtual(double dx, double dy)
    {
        // Probar el movimiento completo; si cae fuera de todas las pantallas, deslizar por un eje.
        if (EnPantalla(_x + dx, _y + dy)) { _x += dx; _y += dy; }
        else if (EnPantalla(_x + dx, _y)) _x += dx;
        else if (EnPantalla(_x, _y + dy)) _y += dy;
    }

    private bool EnPantalla(double x, double y)
    {
        foreach (var p in _pantallas)
            if (p.Contains((int)x, (int)y)) return true;
        return false;
    }

    private void EnviarRueda(in Native.RAWMOUSE m)
    {
        if ((m.usButtonFlags & (Native.RI_MOUSE_WHEEL | Native.RI_MOUSE_HWHEEL)) != 0)
            Enviar(Rueda(m));
    }

    private static Native.INPUT Rueda(in Native.RAWMOUSE m)
    {
        bool horizontal = (m.usButtonFlags & Native.RI_MOUSE_HWHEEL) != 0;
        uint delta = unchecked((uint)(short)m.usButtonData);
        return Mouse(0, 0, horizontal ? Native.MOUSEEVENTF_HWHEEL : Native.MOUSEEVENTF_WHEEL, delta);
    }

    /// <summary>Movimiento absoluto a un píxel del escritorio virtual.</summary>
    private Native.INPUT MoverA(int x, int y)
    {
        // +1 para que el redondeo de Windows (norm * ancho / 65536) caiga en el píxel exacto.
        int nx = (int)((x - _virtual.Left) * 65536L / _virtual.Width) + 1;
        int ny = (int)((y - _virtual.Top) * 65536L / _virtual.Height) + 1;
        return Mouse(nx, ny, Native.MOUSEEVENTF_MOVE | Native.MOUSEEVENTF_ABSOLUTE | Native.MOUSEEVENTF_VIRTUALDESK);
    }

    private static Native.INPUT Mouse(int dx, int dy, uint flags, uint dato = 0)
    {
        var e = new Native.INPUT { type = Native.INPUT_MOUSE };
        e.u.mi.dx = dx;
        e.u.mi.dy = dy;
        e.u.mi.dwFlags = flags;
        e.u.mi.mouseData = dato;
        e.u.mi.dwExtraInfo = Marca;
        return e;
    }

    private static void Enviar(params Native.INPUT[] entradas) =>
        Native.SendInput((uint)entradas.Length, entradas, Marshal.SizeOf<Native.INPUT>());
}
