using System.Runtime.InteropServices;

namespace MultiCursor;

/// <summary>
/// Ventana principal: identifica dispositivos con Raw Input, empareja el mouse del usuario 2,
/// y lanza la prueba de bloqueo o una sesión en modo Switched.
/// Salida de emergencia: Ctrl+Alt+Shift+Q, detectada desde Raw Input.
/// </summary>
internal sealed class VentanaDiagnostico : Form
{
    private sealed class Dispositivo
    {
        public required string Etiqueta;
        public required string Tipo;
        public required string Nombre;
        public bool EsU2;
        public long Eventos;
        public long EventosEnBloqueo;
        public string Ultimo = "";
        public DateTime UltimaVez;
    }

    private enum Modo { Reposo, PruebaBloqueo, Sesion }
    private enum Emparejar { Nada, Mouse, Teclado }

    private const ushort BotonesAbajo = 0x0001 | 0x0004 | 0x0010 | 0x0040 | 0x0100;

    private readonly Dictionary<IntPtr, Dispositivo> _dispositivos = new();
    private readonly BloqueoEntrada _bloqueo = new();
    private readonly Config _config = Config.Cargar();
    private readonly CursorVirtual _cursor = new();
    private readonly string _rutaRegistro = Path.Combine(Config.Carpeta, "multicursor-registro.txt");

    private readonly ListView _lista = new();
    private readonly TextBox _registro = new();
    private readonly Button _botonSesion = new();
    private readonly Button _botonEmparejar = new();
    private readonly Button _botonEmparejarTeclado = new();
    private readonly ComboBox _modoSesion = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 190 };
    private readonly ComboBox _pantallaU2 = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 260 };
    private readonly Button _botonBloqueo = new();
    private readonly NumericUpDown _segundos = new();
    private readonly NumericUpDown _sensibilidad = new();
    private readonly Label _estado = new();
    private readonly System.Windows.Forms.Timer _refresco = new() { Interval = 250 };
    private readonly System.Windows.Forms.Timer _fin = new();
    private readonly System.Windows.Forms.Timer _rapido = new() { Interval = 15 };
    private bool _pasoDirectoAnotado;
    private readonly HashSet<uint> _extraSinDispositivo = new(); // diagnóstico del "mouse sin dispositivo"
    private bool _tecladoSeparado = true;
    private readonly CheckBox _separarTeclados = new() { Text = "Separar teclados", AutoSize = true, Margin = new Padding(8, 5, 0, 0) };

    private Modo _modo = Modo.Reposo;
    private Sesion? _sesion;
    private Emparejar _emparejando;
    private int _numMouse, _numTeclado;
    private bool _ctrl, _alt, _shift;
    private long _rawMouseEnBloqueo, _rawTeclasEnBloqueo;
    private DateTime _finPrevisto;

    public VentanaDiagnostico()
    {
        Text = "MultiCursor";
        ClientSize = new Size(980, 600);
        StartPosition = FormStartPosition.CenterScreen;

        var arriba = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(6) };

        _botonEmparejar.Text = "Emparejar mouse del usuario 2";
        _botonEmparejar.AutoSize = true;
        _botonEmparejar.Click += (_, _) => EmpezarEmparejamiento(Emparejar.Mouse);

        _botonEmparejarTeclado.Text = "Emparejar teclado del usuario 2";
        _botonEmparejarTeclado.AutoSize = true;
        _botonEmparejarTeclado.Click += (_, _) => EmpezarEmparejamiento(Emparejar.Teclado);

        _modoSesion.Items.Add("Mixto (recomendado)");
        _modoSesion.Items.Add("Multiplex (todo por mensajes)");
        _modoSesion.Items.Add("Switched (por turnos)");
        _modoSesion.SelectedIndex = _config.Modo switch { "Multiplex" => 1, "Switched" => 2, _ => 0 };

        _pantallaU2.Items.Add("(sin reparto de pantallas)");
        int elegida = -1;
        foreach (var p in Screen.AllScreens)
        {
            _pantallaU2.Items.Add($"{p.DeviceName.TrimStart('\\', '.')}  {p.Bounds.Width}x{p.Bounds.Height}{(p.Primary ? "  (principal)" : "")}");
            if (p.DeviceName == _config.PantallaU2) elegida = _pantallaU2.Items.Count - 1;
            else if (elegida < 0 && _config.PantallaU2 is null && !p.Primary) elegida = _pantallaU2.Items.Count - 1;
        }
        _pantallaU2.SelectedIndex = Math.Max(elegida, 0);

        _botonSesion.Text = "Iniciar sesión";
        _botonSesion.AutoSize = true;
        _botonSesion.Click += (_, _) => IniciarSesion();

        _botonBloqueo.Text = "Probar bloqueo";
        _botonBloqueo.AutoSize = true;
        _botonBloqueo.Click += (_, _) => IniciarPruebaBloqueo();

        _segundos.Minimum = 5; _segundos.Maximum = 3600; _segundos.Width = 60;
        _segundos.Value = Math.Clamp(_config.SegundosLimite, 5, 3600);

        _sensibilidad.Minimum = 0.2m; _sensibilidad.Maximum = 5m; _sensibilidad.Increment = 0.1m;
        _sensibilidad.DecimalPlaces = 1; _sensibilidad.Width = 50;
        _sensibilidad.Value = (decimal)Math.Clamp(_config.Sensibilidad, 0.2, 5.0);

        _estado.AutoSize = true;
        _estado.Margin = new Padding(6, 7, 0, 0);
        _estado.Text = "Emergencia: Ctrl+Alt+Shift+Q.";

        Label Texto(string t) => new() { Text = t, AutoSize = true, Margin = new Padding(8, 7, 0, 0) };
        arriba.Controls.Add(_botonEmparejar);
        arriba.Controls.Add(_botonEmparejarTeclado);
        arriba.Controls.Add(Texto("Pantalla del usuario 2:"));
        arriba.Controls.Add(_pantallaU2);
        arriba.Controls.Add(Texto("Modo:"));
        arriba.Controls.Add(_modoSesion);
        arriba.Controls.Add(_botonSesion);
        arriba.Controls.Add(_botonBloqueo);
        arriba.Controls.Add(Texto("Límite (s):"));
        arriba.Controls.Add(_segundos);
        arriba.Controls.Add(Texto("Velocidad usuario 2:"));
        arriba.Controls.Add(_sensibilidad);
        _separarTeclados.Checked = _config.SepararTeclados;
        arriba.Controls.Add(_separarTeclados);
        arriba.Controls.Add(_estado);

        _lista.Dock = DockStyle.Fill;
        _lista.View = View.Details;
        _lista.FullRowSelect = true;
        _lista.Columns.Add("Dispositivo", 90);
        _lista.Columns.Add("Usuario", 70);
        _lista.Columns.Add("Eventos", 80);
        _lista.Columns.Add("Último", 170);
        _lista.Columns.Add("Nombre de dispositivo (estable)", 540);

        _registro.Dock = DockStyle.Bottom;
        _registro.Height = 230;
        _registro.Multiline = true;
        _registro.ReadOnly = true;
        _registro.ScrollBars = ScrollBars.Vertical;
        _registro.Font = new Font("Consolas", 9f);

        Controls.Add(_lista);
        Controls.Add(_registro);
        Controls.Add(arriba);

        _refresco.Tick += (_, _) => RefrescarLista();
        _fin.Tick += (_, _) => Terminar("tiempo cumplido");
        _rapido.Tick += (_, _) => RecuperarTeclasPerdidas();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);

        // Mouse (página 0x01, uso 0x02) y teclado (0x01, 0x06). INPUTSINK: recibir aunque
        // la ventana no esté en primer plano.
        var registro = new[]
        {
            new Native.RAWINPUTDEVICE { usUsagePage = 1, usUsage = 2, dwFlags = Native.RIDEV_INPUTSINK, hwndTarget = Handle },
            new Native.RAWINPUTDEVICE { usUsagePage = 1, usUsage = 6, dwFlags = Native.RIDEV_INPUTSINK, hwndTarget = Handle },
        };
        if (!Native.RegisterRawInputDevices(registro, (uint)registro.Length, (uint)Marshal.SizeOf<Native.RAWINPUTDEVICE>()))
            Anotar($"ERROR: RegisterRawInputDevices falló (código {Marshal.GetLastWin32Error()}).");
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Anotar($"--- Inicio. Registro en: {_rutaRegistro}");
        ListarDispositivosConectados();
        Anotar($"Mouse del usuario 2: {_config.MouseU2 ?? "(sin emparejar)"}");
        Anotar($"Teclado del usuario 2: {_config.TecladoU2 ?? "(sin emparejar)"}");
        foreach (var p in Screen.AllScreens)
            Anotar($"Pantalla {p.DeviceName}: {p.Bounds}{(p.Primary ? " principal" : "")}");
        _refresco.Start();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        Terminar("cierre de la ventana");
        base.OnFormClosing(e);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _bloqueo.Dispose();
        _cursor.Dispose();
        Anotar("--- Fin.");
        base.OnFormClosed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Native.WM_INPUT)
            ProcesarRawInput(m.LParam);
        base.WndProc(ref m); // DefWindowProc libera el búfer de WM_INPUT
    }

    // ---------------------------------------------------------------- Raw Input

    private void ProcesarRawInput(IntPtr hRawInput)
    {
        uint tamCabecera = (uint)Marshal.SizeOf<Native.RAWINPUTHEADER>();
        uint tam = 0;
        Native.GetRawInputData(hRawInput, Native.RID_INPUT, IntPtr.Zero, ref tam, tamCabecera);
        if (tam == 0) return;

        IntPtr buf = Marshal.AllocHGlobal((int)tam);
        try
        {
            if (Native.GetRawInputData(hRawInput, Native.RID_INPUT, buf, ref tam, tamCabecera) != tam) return;
            var cab = Marshal.PtrToStructure<Native.RAWINPUTHEADER>(buf);
            IntPtr datos = buf + (int)tamCabecera;
            bool fisico = cab.hDevice != IntPtr.Zero;

            if (cab.dwType == Native.RIM_TYPEMOUSE)
            {
                var mouse = Marshal.PtrToStructure<Native.RAWMOUSE>(datos);
                if (!fisico && mouse.ulExtraInformation == Sesion.Marca) return; // eco de lo que inyectamos
                ProcesarMouse(cab.hDevice, fisico, mouse);
            }
            else if (cab.dwType == Native.RIM_TYPEKEYBOARD)
            {
                var tecla = Marshal.PtrToStructure<Native.RAWKEYBOARD>(datos);
                if (!fisico && tecla.ExtraInformation == Sesion.Marca) return;
                ProcesarTecla(cab.hDevice, fisico, tecla);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private void ProcesarMouse(IntPtr hDevice, bool fisico, in Native.RAWMOUSE mouse)
    {
        var d = ObtenerDispositivo(hDevice, esMouse: true);
        Contar(d, ref _rawMouseEnBloqueo, fisico);
        bool absoluto = (mouse.usFlags & Native.MOUSE_MOVE_ABSOLUTE) != 0;
        if (mouse.usButtonFlags != 0)
        {
            d.Ultimo = DescribirBotones(mouse.usButtonFlags);
            if (_modo == Modo.Reposo && (mouse.usButtonFlags & (Native.RI_MOUSE_WHEEL | Native.RI_MOUSE_HWHEEL)) == 0)
                Anotar($"{d.Etiqueta}: {d.Ultimo}");
        }
        else
        {
            d.Ultimo = $"mover ({mouse.lLastX}, {mouse.lLastY}){(absoluto ? " abs" : "")}";
        }

        if (_emparejando == Emparejar.Mouse && fisico && (mouse.usButtonFlags & BotonesAbajo) != 0)
        {
            TerminarEmparejamiento(d);
            return;
        }

        if (_modo == Modo.Sesion && _sesion is not null)
        {
            // Sin identificador no se sabe si es físico o inyectado por otro programa: se ignora
            // (si era inyectado, ya pasó el hook por su cuenta).
            if (!fisico)
            {
                _sesion.SinDispositivo++;
                if (_extraSinDispositivo.Count < 8) _extraSinDispositivo.Add(mouse.ulExtraInformation);
            }
            else if (d.EsU2) _sesion.MouseU2(mouse);
            else _sesion.MouseU1(mouse);
        }
    }

    private void ProcesarTecla(IntPtr hDevice, bool fisico, in Native.RAWKEYBOARD tecla)
    {
        var d = ObtenerDispositivo(hDevice, esMouse: false);
        Contar(d, ref _rawTeclasEnBloqueo, fisico);
        bool abajo = (tecla.Flags & Native.RI_KEY_BREAK) == 0;
        // La tecla concreta solo se muestra en pantalla; no se escribe en el archivo.
        d.Ultimo = $"{(Keys)tecla.VKey} {(abajo ? "abajo" : "arriba")}";

        if (_emparejando == Emparejar.Teclado && fisico && abajo && tecla.VKey != 0xFF)
        {
            TerminarEmparejamiento(d);
            return;
        }

        switch ((Keys)tecla.VKey)
        {
            case Keys.ControlKey: _ctrl = abajo; break;
            case Keys.Menu: _alt = abajo; break;
            case Keys.ShiftKey: _shift = abajo; break;
            case Keys.Q when abajo && _ctrl && _alt && _shift:
                SalidaDeEmergencia();
                return; // la Q de emergencia no se reinyecta
        }

        if (_modo == Modo.Sesion && _sesion is not null)
        {
            // false: esa tecla ya llegó al sistema por paso directo o recuperación.
            if (!_tecladoSeparado) return; // teclados sin tocar: Windows ya entregó la tecla
            if (BloqueoEntrada.EsMultimedia(tecla.VKey)) return; // el hook las deja pasar siempre
            if (fisico && !_bloqueo.RawTecla(tecla.MakeCode, !abajo)) { AnotarPasoDirecto(); return; }
            if (fisico) _sesion.Tecla(tecla, d.EsU2);
            else _sesion.SinDispositivo++;
        }
    }

    private void Contar(Dispositivo d, ref long contadorBloqueo, bool fisico)
    {
        d.Eventos++;
        d.UltimaVez = DateTime.Now;
        if (_modo != Modo.Reposo && fisico)
        {
            d.EventosEnBloqueo++;
            contadorBloqueo++;
        }
    }

    private Dispositivo ObtenerDispositivo(IntPtr hDevice, bool esMouse)
    {
        if (_dispositivos.TryGetValue(hDevice, out var d)) return d;

        string nombre = hDevice == IntPtr.Zero ? "(sin dispositivo: entrada inyectada o sintética)" : NombreDispositivo(hDevice);
        d = new Dispositivo
        {
            Etiqueta = esMouse ? $"Mouse {++_numMouse}" : $"Teclado {++_numTeclado}",
            Tipo = esMouse ? "mouse" : "teclado",
            Nombre = nombre,
            EsU2 = hDevice != IntPtr.Zero && _config.EsDelUsuario2(nombre),
        };
        _dispositivos[hDevice] = d;
        if (_modo == Modo.Reposo) Anotar($"Nuevo dispositivo activo -> {d.Etiqueta}: {nombre}");
        return d;
    }

    private static string NombreDispositivo(IntPtr hDevice)
    {
        uint caracteres = 0;
        Native.GetRawInputDeviceInfoW(hDevice, Native.RIDI_DEVICENAME, IntPtr.Zero, ref caracteres);
        if (caracteres == 0) return "(nombre desconocido)";
        IntPtr buf = Marshal.AllocHGlobal((int)(caracteres + 1) * 2);
        try
        {
            uint r = Native.GetRawInputDeviceInfoW(hDevice, Native.RIDI_DEVICENAME, buf, ref caracteres);
            return r == unchecked((uint)-1) || r == 0 ? "(nombre desconocido)" : Marshal.PtrToStringUni(buf) ?? "";
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private void ListarDispositivosConectados()
    {
        uint n = 0;
        uint tam = (uint)Marshal.SizeOf<Native.RAWINPUTDEVICELIST>();
        Native.GetRawInputDeviceList(null, ref n, tam);
        if (n == 0) { Anotar("No se pudo enumerar dispositivos."); return; }
        var lista = new Native.RAWINPUTDEVICELIST[n];
        uint leidos = Native.GetRawInputDeviceList(lista, ref n, tam);
        if (leidos == unchecked((uint)-1)) { Anotar("No se pudo enumerar dispositivos."); return; }

        Anotar("Dispositivos que Windows declara (pueden ser más que los físicos):");
        for (int i = 0; i < leidos; i++)
        {
            string tipo = lista[i].dwType switch
            {
                Native.RIM_TYPEMOUSE => "mouse",
                Native.RIM_TYPEKEYBOARD => "teclado",
                _ => "",
            };
            if (tipo.Length == 0) continue; // otros HID no interesan
            Anotar($"    [{tipo}] {NombreDispositivo(lista[i].hDevice)}");
        }
    }

    private static string DescribirBotones(ushort f)
    {
        var partes = new List<string>();
        if ((f & 0x0001) != 0) partes.Add("izq abajo");
        if ((f & 0x0002) != 0) partes.Add("izq arriba");
        if ((f & 0x0004) != 0) partes.Add("der abajo");
        if ((f & 0x0008) != 0) partes.Add("der arriba");
        if ((f & 0x0010) != 0) partes.Add("medio abajo");
        if ((f & 0x0020) != 0) partes.Add("medio arriba");
        if ((f & 0x0400) != 0) partes.Add("rueda");
        if ((f & 0x0800) != 0) partes.Add("rueda horizontal");
        return partes.Count > 0 ? string.Join(", ", partes) : $"botón 0x{f:X}";
    }

    // ---------------------------------------------------------------- Emparejamiento

    private void EmpezarEmparejamiento(Emparejar que)
    {
        if (_modo != Modo.Reposo) return;
        _emparejando = que;
        _estado.Text = que == Emparejar.Mouse
            ? "Haz clic con el mouse del USUARIO 2 (cualquier botón, en cualquier sitio)."
            : "Pulsa una tecla en el teclado del USUARIO 2.";
    }

    private void TerminarEmparejamiento(Dispositivo elegido)
    {
        _emparejando = Emparejar.Nada;
        if (elegido.Tipo == "mouse") _config.MouseU2 = elegido.Nombre;
        else _config.TecladoU2 = elegido.Nombre;
        _config.Guardar();
        foreach (var d in _dispositivos.Values)
            d.EsU2 = !d.Nombre.StartsWith('(') && _config.EsDelUsuario2(d.Nombre);
        _estado.Text = $"{elegido.Etiqueta} es ahora del usuario 2.";
        Anotar($"Emparejado: {elegido.Etiqueta} -> usuario 2 ({elegido.Nombre})");
    }

    // ---------------------------------------------------------------- Sesión y prueba de bloqueo

    private void IniciarSesion()
    {
        if (_modo == Modo.Sesion) { Terminar("botón Detener"); return; }
        if (_modo != Modo.Reposo) return;
        if (_config.MouseU2 is null)
        {
            MessageBox.Show(this, "Primero empareja el mouse del usuario 2.", "MultiCursor",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        int seg = (int)_segundos.Value;
        var modo = (ModoSesion)Math.Max(_modoSesion.SelectedIndex, 0);

        // Reparto de pantallas: una para el usuario 2, otra (la principal si se puede) para el 1.
        var pantallas = Screen.AllScreens;
        Screen? pantalla2 = _pantallaU2.SelectedIndex >= 1 ? pantallas.ElementAtOrDefault(_pantallaU2.SelectedIndex - 1) : null;
        Screen? pantalla1 = pantalla2 is null ? null
            : pantallas.Where(p => p != pantalla2).OrderByDescending(p => p.Primary).FirstOrDefault();
        if (pantalla1 is null) pantalla2 = null; // con una sola pantalla no hay reparto

        string explicacion = modo switch
        {
            ModoSesion.Mixto =>
                "• Usuario 2 (Mixto): flecha naranja propia. Sus clics van directo a la ventana bajo su flecha.\n" +
                "  Para escribir, primero debe hacer clic en su ventana; cada tecla le pasa el foco un instante.\n",
            ModoSesion.Multiplex =>
                "• Usuario 2 (Multiplex): clics y teclas van como mensajes a la ventana bajo su flecha,\n" +
                "  sin tocar el cursor ni el foco del usuario 1. Muchos programas no aceptan texto así.\n",
            _ => "• Usuario 2 (Switched): toma prestado el cursor para cada clic y el foco para cada tecla.\n",
        };
        var respuesta = MessageBox.Show(this,
            $"Sesión de {seg} segundos.\n\n" +
            "• Usuario 1: cursor y foco normales de Windows.\n" + explicacion +
            (pantalla2 is null ? "• Sin reparto de pantallas.\n" : $"• Usuario 2 en {pantalla2.DeviceName}; usuario 1 en {pantalla1!.DeviceName}.\n") +
            (_config.TecladoU2 is null ? "• AVISO: el usuario 2 no tiene teclado emparejado.\n" : "") +
            "\nPara cortar: Ctrl+Alt+Shift+Q o el botón Detener.\n" +
            $"Si algo falla, la aplicación se cierra sola a los {seg + 3} segundos.",
            "Iniciar sesión", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
        if (respuesta != DialogResult.OK) return;

        _config.SegundosLimite = seg;
        _config.Sensibilidad = (double)_sensibilidad.Value;
        _config.Modo = modo.ToString();
        _config.PantallaU2 = _pantallaU2.SelectedIndex >= 1 ? pantalla2?.DeviceName : "";
        _config.Guardar();

        _tecladoSeparado = _separarTeclados.Checked;
        _config.SepararTeclados = _tecladoSeparado;
        _config.Guardar();
        if (!Bloquear(seg, recuperarTeclas: true, bloquearTeclado: _tecladoSeparado)) return;
        _rapido.Start();
        _cursor.Show();
        _sesion = new Sesion(modo, _cursor, _config.Sensibilidad, pantalla1?.Bounds, pantalla2?.Bounds, Anotar);
        _modo = Modo.Sesion;
        _botonSesion.Text = "Detener";
        ActivarControles(false);
        try
        {
            var otros = System.Diagnostics.Process.GetProcesses()
                .Select(p => p.ProcessName)
                .Where(n => n.Contains("mousemux", StringComparison.OrdinalIgnoreCase)
                         || n.Contains("razer", StringComparison.OrdinalIgnoreCase)
                         || n.Contains("autohotkey", StringComparison.OrdinalIgnoreCase))
                .Distinct().ToArray();
            if (otros.Length > 0) Anotar("Programas en marcha que también manipulan la entrada: " + string.Join(", ", otros));
        }
        catch (Exception) { }
        Anotar($"=== Sesión iniciada ({modo}, teclados {(_tecladoSeparado ? "separados" : "compartidos")}, {seg} s, velocidad U2 {_config.Sensibilidad:0.0}, " +
               $"pantalla U2: {pantalla2?.DeviceName ?? "sin reparto"}) ===");
    }

    private void ActivarControles(bool si)
    {
        _botonEmparejar.Enabled = _botonEmparejarTeclado.Enabled = _botonBloqueo.Enabled = si;
        _separarTeclados.Enabled = si;
        _modoSesion.Enabled = _pantallaU2.Enabled = _segundos.Enabled = _sensibilidad.Enabled = si;
    }

    private void IniciarPruebaBloqueo()
    {
        if (_modo != Modo.Reposo) return;
        int seg = Math.Min((int)_segundos.Value, 60);
        var respuesta = MessageBox.Show(this,
            $"Durante {seg} segundos el mouse y el teclado NO responderán.\n\n" +
            "Mientras tanto, mueve los dos mouse y pulsa teclas en los dos teclados.\n\n" +
            "Para cortar antes: Ctrl+Alt+Shift+Q.\n" +
            $"Si algo falla, la aplicación se cierra sola a los {seg + 3} segundos " +
            "(y Ctrl+Alt+Supr siempre funciona).",
            "Prueba de bloqueo", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (respuesta != DialogResult.OK) return;

        if (!Bloquear(seg, recuperarTeclas: false)) return;
        _modo = Modo.PruebaBloqueo;
        _botonSesion.Enabled = false;
        ActivarControles(false);
        Anotar($"=== Bloqueo iniciado ({seg} s) ===");
    }

    /// <summary>
    /// Teclas que el hook bloqueó pero Raw Input no entregó (menú Inicio, barra de tareas o un
    /// programa elevado activo): se devuelven al sistema para que ningún teclado quede muerto.
    /// </summary>
    private void RecuperarTeclasPerdidas()
    {
        var perdidas = _bloqueo.Revisar();
        if (perdidas is not null)
        {
            foreach (var t in perdidas)
                Sesion.InyectarTecla(t.Vk, t.Scan, t.Extendida, t.Arriba);
            // Solo la clase de tecla (modificador o no), nunca cuál.
            Anotar($"Raw Input no confirmó {perdidas.Count} tecla(s) a tiempo; reinyectadas: " +
                   string.Join(", ", perdidas.Select(BloqueoEntrada.Clase)) +
                   $". Ventana activa: '{ClaseVentanaActiva()}'.");
        }
        AnotarPasoDirecto();
    }

    private void AnotarPasoDirecto()
    {
        if (_bloqueo.PasoDirecto == _pasoDirectoAnotado) return;
        _pasoDirectoAnotado = _bloqueo.PasoDirecto;
        Anotar(_pasoDirectoAnotado
            ? $"Teclado en paso directo: Windows no entrega las teclas con la ventana '{ClaseVentanaActiva()}' activa."
            : "Teclado separado por usuario otra vez.");
    }

    private static string ClaseVentanaActiva()
    {
        var clase = new char[128];
        int n = Native.GetClassNameW(Native.GetForegroundWindow(), clase, clase.Length);
        return new string(clase, 0, Math.Max(n, 0));
    }

    private bool Bloquear(int seg, bool recuperarTeclas, bool bloquearTeclado = true)
    {
        _emparejando = Emparejar.Nada;
        _rawMouseEnBloqueo = _rawTeclasEnBloqueo = 0;
        foreach (var d in _dispositivos.Values) d.EventosEnBloqueo = 0;
        try
        {
            _bloqueo.Iniciar(seg, recuperarTeclas, bloquearTeclado);
            _extraSinDispositivo.Clear();
            _pasoDirectoAnotado = false;
        }
        catch (Exception ex)
        {
            Anotar("ERROR: " + ex.Message);
            return false;
        }
        _finPrevisto = DateTime.Now.AddSeconds(seg);
        _fin.Interval = seg * 1000;
        _fin.Start();
        return true;
    }

    private void Terminar(string motivo)
    {
        _fin.Stop();
        _rapido.Stop();
        if (_modo == Modo.Reposo) return;
        var modo = _modo;
        _modo = Modo.Reposo;

        _sesion?.Terminar();
        _bloqueo.Detener();
        _cursor.Hide();
        _botonSesion.Text = "Iniciar sesión";
        _botonSesion.Enabled = true;
        ActivarControles(true);
        _estado.Text = "Terminado. Mira el resultado abajo. Emergencia: Ctrl+Alt+Shift+Q.";

        Anotar($"=== {(modo == Modo.Sesion ? "Sesión terminada" : "Bloqueo terminado")} ({motivo}) ===");
        Anotar($"Hook bloqueó:        {_bloqueo.MouseBloqueados} eventos de mouse, {_bloqueo.TeclasBloqueadas} de teclado.");
        Anotar($"Raw Input recibió:   {_rawMouseEnBloqueo} eventos de mouse, {_rawTeclasEnBloqueo} de teclado (físicos).");
        foreach (var d in _dispositivos.Values.Where(d => d.EventosEnBloqueo > 0))
            Anotar($"    {d.Etiqueta}{(d.EsU2 ? " (usuario 2)" : "")}: {d.EventosEnBloqueo} eventos");
        Anotar(Veredicto("mouse", _bloqueo.MouseBloqueados, _rawMouseEnBloqueo));
        Anotar(Veredicto("teclado", _bloqueo.TeclasBloqueadas, _rawTeclasEnBloqueo));

        if (modo == Modo.Sesion && _sesion is { } s)
        {
            Anotar($"Usuario 1: {s.MouseReinyectados} eventos de mouse reinyectados. Teclas reinyectadas: {s.TeclasReinyectadas}.");
            Anotar($"Usuario 2: {s.ClicsU2} pulsaciones de botón, {s.TeclasU2} teclas. Descartados: {s.Descartados}. Mensajes rechazados: {s.FallosEnvio}.");
            Anotar($"Teclas del usuario 2 perdidas por no haber hecho clic antes en una ventana: {s.TeclasU2SinVentana}. " +
                   $"Cambios de foco: {s.CambiosFoco}, fallidos: {s.FallosFoco}.");
            foreach (var d in _dispositivos.Values.Where(d => d.Tipo == "teclado" && d.EventosEnBloqueo > 0))
                Anotar($"    {d.Etiqueta} es del {(d.EsU2 ? "usuario 2" : "usuario 1")}: {d.Nombre}");
            Anotar($"Teclado: {_bloqueo.TeclasRecuperadas} teclas recuperadas, {_bloqueo.TeclasEnPasoDirecto} en paso directo, " +
                   $"{_bloqueo.VecesPasoDirecto} entradas en paso directo.");
            int conf = _bloqueo.HookAntesQueRaw;
            Anotar($"Orden hook/Raw Input: hook primero {conf} (espera media {(conf > 0 ? _bloqueo.EsperaRawSumaMs / conf : 0)} ms, " +
                   $"máxima {_bloqueo.EsperaRawMaxMs} ms, {_bloqueo.EsperasLargas} de más de 30 ms), Raw Input primero {_bloqueo.RawAntesQueHook}, " +
                   $"Raw Input sin hook {_bloqueo.RawSinHook}.");
            Anotar($"Teclas fabricadas por Windows descartadas (AltGr, etc.): {_bloqueo.TeclasSinteticas}. Multimedia sin tocar: {_bloqueo.TeclasMultimedia}.");
            if (_extraSinDispositivo.Count > 0)
                Anotar("Mouse sin dispositivo, marcas dwExtraInfo vistas: " +
                       string.Join(", ", _extraSinDispositivo.Select(x => $"0x{x:X}")) + ".");
            Anotar($"Envíos de entrada rechazados por Windows: {Sesion.EnviosRechazados}.");
            Anotar($"Eventos sin dispositivo ignorados: {s.SinDispositivo}. Pasaron el hook como inyectados: " +
                   $"{_bloqueo.MouseInyectados} de mouse, {_bloqueo.TeclasInyectadas} de teclado.");
        }
        _sesion = null;
    }

    private static string Veredicto(string que, long bloqueados, long raw)
    {
        if (bloqueados == 0) return $"RESULTADO {que}: sin datos (no hubo actividad).";
        if (raw == 0) return $"RESULTADO {que}: MAL. El hook bloqueó eventos pero Raw Input no recibió ninguno.";
        return $"RESULTADO {que}: BIEN. Raw Input sigue llegando con el hook bloqueando.";
    }

    private void SalidaDeEmergencia()
    {
        if (_modo != Modo.Reposo)
        {
            Terminar("salida de emergencia");
            _ctrl = _alt = _shift = false; // las teclas se sueltan fuera de nuestra vista
        }
        else
        {
            Close();
        }
    }

    // ---------------------------------------------------------------- Interfaz

    private void RefrescarLista()
    {
        _sesion?.Mantener();
        if (_modo != Modo.Reposo)
        {
            double quedan = Math.Max(0, (_finPrevisto - DateTime.Now).TotalSeconds);
            _estado.Text = $"{(_modo == Modo.Sesion ? "SESIÓN ACTIVA" : "BLOQUEANDO")}. Quedan {quedan:0} s. Emergencia: Ctrl+Alt+Shift+Q.";
        }

        _lista.BeginUpdate();
        int i = 0;
        foreach (var d in _dispositivos.Values)
        {
            ListViewItem item;
            if (i < _lista.Items.Count) item = _lista.Items[i];
            else
            {
                item = new ListViewItem(new[] { "", "", "", "", "" });
                _lista.Items.Add(item);
            }
            bool reciente = (DateTime.Now - d.UltimaVez).TotalMilliseconds < 400;
            Poner(item, 0, d.Etiqueta);
            Poner(item, 1, d.EsU2 ? "Usuario 2" : "Usuario 1");
            Poner(item, 2, d.Eventos.ToString());
            Poner(item, 3, d.Ultimo);
            Poner(item, 4, d.Nombre);
            var fondo = reciente ? Color.LightGreen : SystemColors.Window;
            if (item.BackColor != fondo) item.BackColor = fondo;
            i++;
        }
        _lista.EndUpdate();
    }

    private static void Poner(ListViewItem item, int columna, string texto)
    {
        if (item.SubItems[columna].Text != texto) item.SubItems[columna].Text = texto;
    }

    private void Anotar(string texto)
    {
        string linea = $"{DateTime.Now:HH:mm:ss.fff}  {texto}";
        if (!_registro.IsDisposed) _registro.AppendText(linea + Environment.NewLine);
        try { File.AppendAllText(_rutaRegistro, linea + Environment.NewLine); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
