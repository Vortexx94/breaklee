using System.Runtime.InteropServices;

namespace MultiCursor;

internal enum ModoSesion { Mixto, Multiplex, Switched }

/// <summary>
/// Sesión con los hooks bloqueando toda la entrada física.
///
/// Usuario 1 (todo dispositivo no emparejado): su entrada se reinyecta con SendInput, así que usa
/// el cursor y el foco reales de Windows. Si hay reparto de pantallas, su cursor queda confinado.
///
/// Usuario 2, según el modo:
///  - Mixto: mouse como en Multiplex; teclado cambiando el foco a su ventana antes de cada tecla
///    y devolviéndolo cuando teclea el usuario 1. El texto llega como entrada real.
///  - Multiplex: no toca ni el cursor ni el foco reales. Sus clics y teclas se envían como mensajes
///    (PostMessage) directamente a la ventana bajo su cursor virtual. Simultáneo de verdad, pero
///    solo funciona en programas que aceptan mensajes sin ser la ventana activa.
///  - Switched: toma prestado el cursor real para cada clic y cambia el foco para cada tecla.
///    Funciona en más programas, pero los dos usuarios se interrumpen.
/// </summary>
internal sealed class Sesion
{
    /// <summary>Marca en dwExtraInfo para reconocer nuestros propios eventos en Raw Input.</summary>
    public const uint Marca = 0x4D434D58;

    // (flag Raw Input abajo, flag arriba, MOUSEEVENTF abajo, MOUSEEVENTF arriba, mouseData,
    //  mensaje WM_xBUTTONDOWN para Multiplex (0 = no soportado), máscara MK_)
    private static readonly (ushort Abajo, ushort Arriba, uint EvAbajo, uint EvArriba, uint Dato, uint Msg, int Mk)[] Botones =
    {
        (0x0001, 0x0002, 0x0002, 0x0004, 0, Native.WM_LBUTTONDOWN, 0x01), // izquierdo
        (0x0004, 0x0008, 0x0008, 0x0010, 0, Native.WM_RBUTTONDOWN, 0x02), // derecho
        (0x0010, 0x0020, 0x0020, 0x0040, 0, Native.WM_MBUTTONDOWN, 0x10), // medio
        (0x0040, 0x0080, 0x0080, 0x0100, 1, 0, 0),                        // X1
        (0x0100, 0x0200, 0x0080, 0x0100, 2, 0, 0),                        // X2
    };

    private readonly ModoSesion _modo;
    private readonly CursorVirtual _cursor;
    private readonly Rectangle _virtual = SystemInformation.VirtualScreen;
    private readonly Rectangle[] _zonaU2;   // pantallas por las que puede moverse el usuario 2
    private readonly Rectangle? _zonaU1;    // confinamiento del cursor real (null = libre)
    private readonly double _sensibilidad;
    private readonly Action<string> _anotar;

    private double _x, _y;          // posición del cursor virtual del usuario 2
    private int _botonesU1;         // botones cuyo "abajo" se entregó (máscara por índice)
    private int _botonesU2;

    // Switched
    private bool _u2TieneCursor;    // el usuario 2 tiene prestado el cursor real
    private Native.POINT _posU1;    // dónde estaba (y sigue virtualmente) el usuario 1
    private IntPtr _ventanaU1, _ventanaU2; // ventana de nivel superior de cada usuario

    // Multiplex
    private IntPtr _capturaU2;      // ventana que recibe el mouse mientras hay un botón pulsado
    private IntPtr _focoU2;         // control que recibe el teclado del usuario 2
    private int _mkU2;              // botones pulsados, como máscara MK_
    private (IntPtr Ventana, int Zona) _noClientePendiente;
    private long _ultimoHover;
    private long _tUltimoClic;
    private IntPtr _hUltimoClic;
    private int _bUltimoClic = -1;
    private Native.POINT _pUltimoClic;
    private readonly byte[] _estadoTeclasU2 = new byte[256];
    private readonly HashSet<ushort> _teclasEnviadasU2 = new();
    private readonly char[] _bufer = new char[8];
    private readonly bool[] _pulsadasU1 = new bool[256], _pulsadasU2 = new bool[256], _inyectadasU2 = new bool[256];

    public long MouseReinyectados, TeclasReinyectadas, ClicsU2, TeclasU2, Descartados, SinDispositivo, FallosEnvio;
    public long CambiosFoco, FallosFoco, TeclasU2SinVentana;

    public Sesion(ModoSesion modo, CursorVirtual cursor, double sensibilidad, Rectangle? zonaU1, Rectangle? zonaU2,
        Action<string> anotar)
    {
        _modo = modo;
        _anotar = anotar;
        EnviosRechazados = 0;
        _cursor = cursor;
        _sensibilidad = sensibilidad;
        _zonaU1 = zonaU1;
        _zonaU2 = zonaU2 is { } z ? new[] { z } : Screen.AllScreens.Select(s => s.Bounds).ToArray();

        // Las teclas de bloqueo del usuario 2 empiezan como estén ahora en el sistema.
        foreach (int vk in new[] { 0x14, 0x90 }) // Bloq Mayús, Bloq Num
            if ((Native.GetKeyState(vk) & 1) != 0) _estadoTeclasU2[vk] = 1;

        Native.GetCursorPos(out var real);
        var inicio = _zonaU2.FirstOrDefault(p => !p.Contains(real.X, real.Y), _zonaU2[0]);
        _x = inicio.Left + inicio.Width / 2;
        _y = inicio.Top + inicio.Height / 2;
        _cursor.Mover((int)_x, (int)_y);
        Mantener();
    }

    /// <summary>Llamar periódicamente: Windows quita el confinamiento del cursor al cambiar de ventana.</summary>
    public void Mantener()
    {
        if (_zonaU1 is { } z && !_u2TieneCursor)
        {
            var r = new Native.RECT { Left = z.Left, Top = z.Top, Right = z.Right, Bottom = z.Bottom };
            Native.ClipCursor(ref r);
        }
    }

    // ============================================================ Usuario 1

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
                var limite = _zonaU1 ?? _virtual;
                _posU1.X = Math.Clamp(_posU1.X + m.lLastX, limite.Left, limite.Right - 1);
                _posU1.Y = Math.Clamp(_posU1.Y + m.lLastY, limite.Top, limite.Bottom - 1);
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
                if (_u2TieneCursor) { Descartados++; }
                else
                {
                    if (_modo == ModoSesion.Switched && Native.GetCursorPos(out var p)) _ventanaU1 = Raiz(Native.WindowFromPoint(p));
                    Enviar(Mouse(0, 0, b.EvAbajo, b.Dato));
                    _botonesU1 |= 1 << i;
                }
            }
            if ((m.usButtonFlags & b.Arriba) != 0 && (_botonesU1 & (1 << i)) != 0)
            {
                Enviar(Mouse(0, 0, b.EvArriba, b.Dato));
                _botonesU1 &= ~(1 << i);
            }
        }

        if (!_u2TieneCursor && TieneRueda(m)) Enviar(Rueda(m));
        MouseReinyectados++;
    }

    // ============================================================ Teclado

    public void Tecla(in Native.RAWKEYBOARD k, bool esU2)
    {
        if (k.VKey == 0xFF) return; // teclas "falsas" que acompañan a Pausa, ImprPant, etc.

        if (esU2 && _modo == ModoSesion.Multiplex)
        {
            TeclaMultiplex(k);
            return;
        }

        bool abajo = (k.Flags & Native.RI_KEY_BREAK) == 0;
        var pulsadas = esU2 ? _pulsadasU2 : _pulsadasU1;
        bool repeticion = abajo && pulsadas[k.VKey & 0xFF];
        bool estabaAbajo = pulsadas[k.VKey & 0xFF];
        pulsadas[k.VKey & 0xFF] = abajo;
        bool modificador = EsModificador(k.VKey);

        // El foco solo se cambia al pulsar una tecla normal: nunca con modificadores sueltos,
        // repeticiones automáticas ni al soltar.
        string accion = "reinyectada";
        if (abajo && !repeticion && !modificador)
        {
            if (_modo == ModoSesion.Mixto)
            {
                IntPtr activa = Native.GetForegroundWindow();
                IntPtr raizU2 = Native.IsWindow(_focoU2) ? Raiz(_focoU2) : IntPtr.Zero;
                if (esU2 && raizU2 != IntPtr.Zero && activa != raizU2)
                {
                    _ventanaU1 = activa;
                    Activar(raizU2);
                }
                else if (!esU2 && raizU2 != IntPtr.Zero && activa == raizU2
                         && _ventanaU1 != IntPtr.Zero && Native.IsWindow(_ventanaU1))
                {
                    Activar(_ventanaU1); // el usuario 1 recupera su ventana
                }
            }
            else if (_modo == ModoSesion.Switched)
            {
                // Cada usuario escribe en "su" ventana: la última donde hizo clic.
                IntPtr destino = esU2 ? _ventanaU2 : _ventanaU1;
                if (destino != IntPtr.Zero && Native.IsWindow(destino) && Native.GetForegroundWindow() != destino)
                    Activar(destino);
            }
        }

        // En Mixto, el usuario 2 sin ventana propia (no ha hecho clic) no escribe en ningún sitio.
        // Lo que ya se pulsó siempre se suelta, para no dejar teclas atascadas.
        bool sinVentana = _modo == ModoSesion.Mixto && esU2 && !Native.IsWindow(_focoU2);
        if (sinVentana && (abajo || !estabaAbajo || !_inyectadasU2[k.VKey & 0xFF]))
        {
            if (abajo && !repeticion) TeclasU2SinVentana++;
            accion = "descartada (usuario 2 sin ventana)";
        }
        else
        {
            uint enviados = Reinyectar(k);
            if (esU2) _inyectadasU2[k.VKey & 0xFF] = abajo;
            if (enviados == 0) accion = $"SendInput RECHAZADA (error {Marshal.GetLastWin32Error()})";
            if (abajo) { if (esU2) TeclasU2++; else TeclasReinyectadas++; }
        }

        if (modificador && !repeticion)
            _anotar($"{(esU2 ? "U2" : "U1")} {NombreModificador(k.VKey)} {(abajo ? "abajo" : "arriba")}: {accion}. " +
                    $"Ventana activa: '{Clase(Native.GetForegroundWindow())}'.");
    }

    private static bool EsModificador(ushort vk) => vk is 0x10 or 0x11 or 0x12 or 0x5B or 0x5C;

    private static string NombreModificador(ushort vk) => vk switch
    {
        0x10 => "Shift", 0x11 => "Ctrl", 0x12 => "Alt", _ => "Windows",
    };

    private static uint Reinyectar(in Native.RAWKEYBOARD k)
    {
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
        return Enviar(entrada);
    }

    private void Activar(IntPtr ventana)
    {
        CambiosFoco++;
        Native.SetForegroundWindow(ventana);
        if (Native.GetForegroundWindow() == ventana) return;

        // Windows puede negarse. Un "soltar Alt" inyectado nos cuenta como origen de la última
        // entrada, que es la condición para poder cambiar la ventana activa.
        var alt = new Native.INPUT { type = Native.INPUT_KEYBOARD };
        alt.u.ki.wVk = 0x12;
        alt.u.ki.dwFlags = Native.KEYEVENTF_KEYUP;
        alt.u.ki.dwExtraInfo = Marca;
        Enviar(alt);
        Native.SetForegroundWindow(ventana);
        if (Native.GetForegroundWindow() == ventana) return;

        if (Native.GetForegroundWindow() != ventana) FallosFoco++;
    }

    /// <summary>
    /// Teclado del usuario 2 en Multiplex. Las teclas que producen texto se envían como WM_CHAR
    /// (calculado con el estado de modificadores propio del usuario 2); el resto como WM_KEYDOWN/UP.
    /// No se envían las dos cosas: el programa destino ya traduce WM_KEYDOWN a WM_CHAR por su cuenta.
    /// </summary>
    private void TeclaMultiplex(in Native.RAWKEYBOARD k)
    {
        ushort vk = k.VKey;
        bool abajo = (k.Flags & Native.RI_KEY_BREAK) == 0;
        bool e0 = (k.Flags & Native.RI_KEY_E0) != 0;

        // Estado propio de teclas: genérica, variante izquierda/derecha y bloqueos.
        byte pulsada = (byte)(abajo ? 0x80 : 0);
        _estadoTeclasU2[vk] = (byte)((_estadoTeclasU2[vk] & 1) | pulsada);
        int especifica = vk switch
        {
            0x10 => k.MakeCode == 0x36 ? 0xA1 : 0xA0,
            0x11 => e0 ? 0xA3 : 0xA2,
            0x12 => e0 ? 0xA5 : 0xA4,
            _ => 0,
        };
        if (especifica != 0) _estadoTeclasU2[especifica] = pulsada;
        // AltGr = Ctrl + Alt: sin el Ctrl, ToUnicodeEx no da los símbolos de AltGr (@, #, [, {...).
        if (vk == 0x12 && e0 && BloqueoEntrada.DistribucionConAltGr)
            _estadoTeclasU2[0x11] = _estadoTeclasU2[0xA2] = pulsada;
        if (abajo && (vk is 0x14 or 0x90 or 0x91)) _estadoTeclasU2[vk] ^= 1;

        bool modificador = vk is 0x10 or 0x11 or 0x12 or 0x14 or 0x90 or 0x91 or 0x5B or 0x5C;
        if (EsModificador(vk) && abajo != _pulsadasU2[vk & 0xFF])
            _anotar($"U2 {NombreModificador(vk)} {(abajo ? "abajo" : "arriba")}: solo estado interno (Multiplex).");
        _pulsadasU2[vk & 0xFF] = abajo;
        if (modificador) return;
        if (_focoU2 == IntPtr.Zero || !Native.IsWindow(_focoU2)) { if (abajo) TeclasU2SinVentana++; return; }

        uint lp = 1u | ((uint)k.MakeCode << 16) | (e0 ? 1u << 24 : 0);

        if (!abajo)
        {
            if (_teclasEnviadasU2.Remove(vk))
                Post(_focoU2, Native.WM_KEYUP, vk, unchecked((int)(lp | 0xC0000000)));
            return;
        }

        TeclasU2++;
        uint hilo = Native.GetWindowThreadProcessId(_focoU2, out _);
        int n = Native.ToUnicodeEx(vk, k.MakeCode, _estadoTeclasU2, _bufer, _bufer.Length, 0, Native.GetKeyboardLayout(hilo));
        if (n < 0) return; // tecla muerta (acento): se combinará con la siguiente

        bool ctrl = (_estadoTeclasU2[0x11] & 0x80) != 0, alt = (_estadoTeclasU2[0x12] & 0x80) != 0;
        bool esTexto = n > 0 && (_bufer[0] >= ' ' || (ctrl && !alt));
        if (esTexto)
        {
            for (int i = 0; i < n; i++)
                Post(_focoU2, Native.WM_CHAR, _bufer[i], unchecked((int)lp));
        }
        else
        {
            // Flechas, Supr, Intro, Retroceso, Tab, F1..F12, etc.
            Post(_focoU2, Native.WM_KEYDOWN, vk, unchecked((int)lp));
            _teclasEnviadasU2.Add(vk);
        }
    }

    // ============================================================ Usuario 2: mouse

    public void MouseU2(in Native.RAWMOUSE m)
    {
        bool absoluto = (m.usFlags & Native.MOUSE_MOVE_ABSOLUTE) != 0;
        bool movio = !absoluto && (m.lLastX != 0 || m.lLastY != 0);
        if (movio)
        {
            MoverVirtual(m.lLastX * _sensibilidad, m.lLastY * _sensibilidad);
            _cursor.Mover((int)_x, (int)_y);
        }

        // El menú Inicio, la barra de tareas y los menús no aceptan clics por mensajes:
        // ahí el usuario 2 toma prestado el cursor real, como en Switched, solo para ese clic.
        bool prestado = _modo == ModoSesion.Switched || _u2TieneCursor;
        if (!prestado && _capturaU2 == IntPtr.Zero && (m.usButtonFlags & (0x0001 | 0x0004 | 0x0010 | 0x0400 | 0x0800)) != 0)
        {
            IntPtr h = Native.WindowFromPoint(PuntoU2());
            prestado = h != IntPtr.Zero && (EsDeSistema(h) || EsDeSistema(Raiz(h)));
        }
        if (prestado) MouseU2Switched(m, movio);
        else MouseU2Multiplex(m, movio);
    }

    private void MouseU2Switched(in Native.RAWMOUSE m, bool movio)
    {
        if (movio && _u2TieneCursor) Enviar(MoverA((int)_x, (int)_y)); // arrastre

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
                    Native.ClipCursor(IntPtr.Zero); // dejar salir el cursor de la pantalla del usuario 1
                }
                _ventanaU2 = Raiz(Native.WindowFromPoint(PuntoU2()));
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

        if (TieneRueda(m) && _botonesU1 == 0)
        {
            if (_u2TieneCursor)
            {
                Enviar(Rueda(m));
            }
            else
            {
                Native.GetCursorPos(out var real);
                Native.ClipCursor(IntPtr.Zero);
                Enviar(MoverA((int)_x, (int)_y), Rueda(m), MoverA(real.X, real.Y));
            }
        }
    }

    private void MouseU2Multiplex(in Native.RAWMOUSE m, bool movio)
    {
        var pt = PuntoU2();

        if (movio)
        {
            if (_capturaU2 != IntPtr.Zero)
            {
                Post(_capturaU2, Native.WM_MOUSEMOVE, _mkU2, Cliente(_capturaU2, pt));
            }
            else if (Environment.TickCount64 - _ultimoHover >= 15)
            {
                _ultimoHover = Environment.TickCount64;
                IntPtr h = Blanco(pt, out int zona);
                if (h != IntPtr.Zero && zona == Native.HTCLIENT)
                    Post(h, Native.WM_MOUSEMOVE, 0, Cliente(h, pt));
            }
        }

        for (int i = 0; i < Botones.Length; i++)
        {
            var b = Botones[i];
            if (b.Msg == 0) continue; // botones laterales: sin soporte en Multiplex

            if ((m.usButtonFlags & b.Abajo) != 0)
            {
                if (_capturaU2 == IntPtr.Zero)
                {
                    IntPtr h = Blanco(pt, out int zona);
                    if (h == IntPtr.Zero) continue;
                    if (zona != Native.HTCLIENT)
                    {
                        // Barra de título y bordes: solo se atienden cerrar, minimizar y maximizar.
                        if (i == 0) _noClientePendiente = (h, zona);
                        continue;
                    }
                    _capturaU2 = h;
                    if (_focoU2 != h)
                        _anotar($"Usuario 2 hizo clic en un control '{Clase(h)}' de una ventana '{Clase(Raiz(h))}'.");
                    _focoU2 = h;
                    // Traer su ventana al frente sin quitarle el foco al usuario 1.
                    Native.SetWindowPos(Raiz(h), Native.HWND_TOP, 0, 0, 0, 0,
                        Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
                }

                long ahora = Environment.TickCount64;
                bool doble = i == _bUltimoClic && _capturaU2 == _hUltimoClic
                    && ahora - _tUltimoClic <= Native.GetDoubleClickTime()
                    && Math.Abs(pt.X - _pUltimoClic.X) <= 4 && Math.Abs(pt.Y - _pUltimoClic.Y) <= 4;
                _bUltimoClic = doble ? -1 : i;
                _hUltimoClic = _capturaU2;
                _tUltimoClic = ahora;
                _pUltimoClic = pt;

                _mkU2 |= b.Mk;
                IntPtr lp = Cliente(_capturaU2, pt);
                Post(_capturaU2, Native.WM_MOUSEMOVE, _mkU2 & ~b.Mk, lp);
                Post(_capturaU2, doble ? b.Msg + 2 : b.Msg, _mkU2, lp); // +2 = WM_xBUTTONDBLCLK
                _botonesU2 |= 1 << i;
                ClicsU2++;
            }

            if ((m.usButtonFlags & b.Arriba) != 0)
            {
                if (i == 0 && _noClientePendiente.Ventana != IntPtr.Zero)
                {
                    var (ventana, zonaAbajo) = _noClientePendiente;
                    _noClientePendiente = default;
                    if (Blanco(pt, out int zonaArriba) == ventana && zonaArriba == zonaAbajo)
                        BotonDeVentana(Raiz(ventana), zonaAbajo);
                    continue;
                }
                if ((_botonesU2 & (1 << i)) == 0) continue;
                _botonesU2 &= ~(1 << i);
                _mkU2 &= ~b.Mk;
                Post(_capturaU2, b.Msg + 1, _mkU2, Cliente(_capturaU2, pt)); // +1 = WM_xBUTTONUP
                if (_botonesU2 == 0) _capturaU2 = IntPtr.Zero;
            }
        }

        if (TieneRueda(m))
        {
            IntPtr h = _capturaU2 != IntPtr.Zero ? _capturaU2 : Blanco(pt, out _);
            if (h != IntPtr.Zero)
            {
                bool horizontal = (m.usButtonFlags & Native.RI_MOUSE_HWHEEL) != 0;
                int wp = ((short)m.usButtonData << 16) | (_mkU2 & 0xFFFF);
                Post(h, horizontal ? Native.WM_MOUSEHWHEEL : Native.WM_MOUSEWHEEL, wp, Empaquetar(pt.X, pt.Y));
            }
        }
    }

    private void BotonDeVentana(IntPtr raiz, int zona)
    {
        int orden = zona switch
        {
            Native.HTCLOSE => Native.SC_CLOSE,
            Native.HTMINBUTTON => Native.SC_MINIMIZE,
            Native.HTMAXBUTTON => Native.IsZoomed(raiz) ? Native.SC_RESTORE : Native.SC_MAXIMIZE,
            _ => 0,
        };
        if (orden != 0) Post(raiz, Native.WM_SYSCOMMAND, orden, IntPtr.Zero);
    }

    /// <summary>Al terminar: soltar lo que el usuario 2 tenga pulsado y liberar el cursor real.</summary>
    public void Terminar()
    {
        if (_modo == ModoSesion.Switched)
        {
            for (int i = 0; i < Botones.Length; i++)
                if ((_botonesU2 & (1 << i)) != 0)
                    Enviar(Mouse(0, 0, Botones[i].EvArriba, Botones[i].Dato));
            if (_u2TieneCursor) Enviar(MoverA(_posU1.X, _posU1.Y));
        }
        else if (_capturaU2 != IntPtr.Zero)
        {
            var pt = PuntoU2();
            for (int i = 0; i < Botones.Length; i++)
                if ((_botonesU2 & (1 << i)) != 0 && Botones[i].Msg != 0)
                    Post(_capturaU2, Botones[i].Msg + 1, 0, Cliente(_capturaU2, pt));
            _capturaU2 = IntPtr.Zero;
        }
        _botonesU2 = 0;
        _u2TieneCursor = false;
        Native.ClipCursor(IntPtr.Zero);
    }

    // ============================================================ Utilidades

    private Native.POINT PuntoU2() => new() { X = (int)_x, Y = (int)_y };

    private void MoverVirtual(double dx, double dy)
    {
        // Probar el movimiento completo; si cae fuera de la zona, deslizar por un eje.
        if (EnZonaU2(_x + dx, _y + dy)) { _x += dx; _y += dy; }
        else if (EnZonaU2(_x + dx, _y)) _x += dx;
        else if (EnZonaU2(_x, _y + dy)) _y += dy;
    }

    private bool EnZonaU2(double x, double y)
    {
        foreach (var p in _zonaU2)
            if (p.Contains((int)x, (int)y)) return true;
        return false;
    }

    private static string Clase(IntPtr h)
    {
        var b = new char[128];
        int n = Native.GetClassNameW(h, b, b.Length);
        return n > 0 ? new string(b, 0, n) : "?";
    }

    private static bool EsDeSistema(IntPtr h) => Clase(h) is "Windows.UI.Core.CoreWindow" or "Shell_TrayWnd"
        or "Shell_SecondaryTrayWnd" or "XamlExplorerHostIslandWindow" or "TopLevelWindowForOverflowXamlIsland"
        or "NotifyIconOverflowWindow" or "#32768";

    /// <summary>Tecla que el hook bloqueó y Raw Input no entregó: se devuelve al sistema tal cual.</summary>
    public static void InyectarTecla(uint vk, uint scan, bool extendida, bool arriba)
    {
        var e = new Native.INPUT { type = Native.INPUT_KEYBOARD };
        e.u.ki.dwExtraInfo = Marca;
        e.u.ki.dwFlags = (arriba ? Native.KEYEVENTF_KEYUP : 0) | (extendida ? Native.KEYEVENTF_EXTENDEDKEY : 0);
        if (scan != 0) { e.u.ki.wScan = (ushort)scan; e.u.ki.dwFlags |= Native.KEYEVENTF_SCANCODE; }
        else e.u.ki.wVk = (ushort)vk;
        Enviar(e);
    }

    private static IntPtr Raiz(IntPtr h) => h == IntPtr.Zero ? IntPtr.Zero : Native.GetAncestor(h, Native.GA_ROOT);

    /// <summary>Ventana bajo el punto (la flecha no cuenta: es transparente a los clics) y su zona.</summary>
    private static IntPtr Blanco(Native.POINT pt, out int zona)
    {
        zona = Native.HTCLIENT;
        IntPtr h = Native.WindowFromPoint(pt);
        for (int intento = 0; intento < 4 && h != IntPtr.Zero; intento++)
        {
            // Tiempo de espera corto: este hilo también atiende los hooks.
            if (Native.SendMessageTimeoutW(h, Native.WM_NCHITTEST, IntPtr.Zero, Empaquetar(pt.X, pt.Y),
                    Native.SMTO_ABORTIFHUNG, 40, out IntPtr r) == IntPtr.Zero)
                return h; // no responde: tratar como zona cliente
            zona = (int)(long)r;
            if (zona != Native.HTTRANSPARENT) return h;
            h = Native.GetAncestor(h, Native.GA_PARENT); // control "transparente": probar con su padre
        }
        zona = Native.HTCLIENT;
        return h;
    }

    private static IntPtr Cliente(IntPtr h, Native.POINT pt)
    {
        Native.ScreenToClient(h, ref pt);
        return Empaquetar(pt.X, pt.Y);
    }

    private static IntPtr Empaquetar(int x, int y) => (IntPtr)(((y & 0xFFFF) << 16) | (x & 0xFFFF));

    private void Post(IntPtr h, uint msg, int wParam, IntPtr lParam)
    {
        if (!Native.PostMessageW(h, msg, (IntPtr)wParam, lParam)) FallosEnvio++;
    }

    private void Post(IntPtr h, uint msg, int wParam, int lParam) => Post(h, msg, wParam, (IntPtr)lParam);

    private static bool TieneRueda(in Native.RAWMOUSE m) =>
        (m.usButtonFlags & (Native.RI_MOUSE_WHEEL | Native.RI_MOUSE_HWHEEL)) != 0;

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

    public static long EnviosRechazados;

    private static uint Enviar(params Native.INPUT[] entradas)
    {
        uint n = Native.SendInput((uint)entradas.Length, entradas, Marshal.SizeOf<Native.INPUT>());
        if (n != entradas.Length) EnviosRechazados++;
        return n;
    }
}
