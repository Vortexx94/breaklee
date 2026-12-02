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
    private readonly Button _botonBloqueo = new();
    private readonly NumericUpDown _segundos = new();
    private readonly NumericUpDown _sensibilidad = new();
    private readonly Label _estado = new();
    private readonly System.Windows.Forms.Timer _refresco = new() { Interval = 250 };
    private readonly System.Windows.Forms.Timer _fin = new();

    private Modo _modo = Modo.Reposo;
    private Sesion? _sesion;
    private bool _emparejando;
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
        _botonEmparejar.Click += (_, _) => EmpezarEmparejamiento();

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
        arriba.Controls.Add(_botonSesion);
        arriba.Controls.Add(_botonBloqueo);
        arriba.Controls.Add(Texto("Límite (s):"));
        arriba.Controls.Add(_segundos);
        arriba.Controls.Add(Texto("Velocidad usuario 2:"));
        arriba.Controls.Add(_sensibilidad);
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
        Anotar(_config.MouseU2 is null
            ? "Usuario 2 sin mouse emparejado."
            : $"Mouse del usuario 2 (guardado): {_config.MouseU2}");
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

        if (_emparejando && fisico && (mouse.usButtonFlags & BotonesAbajo) != 0)
        {
            TerminarEmparejamiento(d);
            return;
        }

        if (_modo == Modo.Sesion && _sesion is not null)
        {
            // Sin identificador no se sabe si es físico o inyectado por otro programa: se ignora
            // (si era inyectado, ya pasó el hook por su cuenta).
            if (!fisico) _sesion.SinDispositivo++;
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
            if (fisico) _sesion.Tecla(tecla);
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
            EsU2 = esMouse && hDevice != IntPtr.Zero && nombre == _config.MouseU2,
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

    private void EmpezarEmparejamiento()
    {
        if (_modo != Modo.Reposo) return;
        _emparejando = true;
        _estado.Text = "Haz clic con el mouse del USUARIO 2 (cualquier botón, en cualquier sitio).";
    }

    private void TerminarEmparejamiento(Dispositivo elegido)
    {
        _emparejando = false;
        _config.MouseU2 = elegido.Nombre;
        _config.Guardar();
        foreach (var d in _dispositivos.Values)
            d.EsU2 = d.Tipo == "mouse" && d.Nombre == elegido.Nombre;
        _estado.Text = $"{elegido.Etiqueta} es ahora el mouse del usuario 2.";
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
        var respuesta = MessageBox.Show(this,
            $"Sesión de {seg} segundos en modo Switched.\n\n" +
            "• Usuario 1: mouse y teclados funcionan como siempre.\n" +
            "• Usuario 2: su mouse mueve la flecha naranja; al hacer clic toma prestado el cursor un instante.\n" +
            "• Lo que se teclee va a la ventana con foco (el clic del usuario 2 le da el foco).\n\n" +
            "Para cortar: Ctrl+Alt+Shift+Q o el botón Detener.\n" +
            $"Si algo falla, la aplicación se cierra sola a los {seg + 3} segundos.",
            "Iniciar sesión", MessageBoxButtons.OKCancel, MessageBoxIcon.Information);
        if (respuesta != DialogResult.OK) return;

        _config.SegundosLimite = seg;
        _config.Sensibilidad = (double)_sensibilidad.Value;
        _config.Guardar();

        if (!Bloquear(seg)) return;
        _cursor.Show();
        _sesion = new Sesion(_cursor, _config.Sensibilidad);
        _modo = Modo.Sesion;
        _botonSesion.Text = "Detener";
        _botonEmparejar.Enabled = _botonBloqueo.Enabled = false;
        Anotar($"=== Sesión iniciada ({seg} s, velocidad U2 {_config.Sensibilidad:0.0}) ===");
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

        if (!Bloquear(seg)) return;
        _modo = Modo.PruebaBloqueo;
        _botonSesion.Enabled = _botonEmparejar.Enabled = _botonBloqueo.Enabled = false;
        Anotar($"=== Bloqueo iniciado ({seg} s) ===");
    }

    private bool Bloquear(int seg)
    {
        _emparejando = false;
        _rawMouseEnBloqueo = _rawTeclasEnBloqueo = 0;
        foreach (var d in _dispositivos.Values) d.EventosEnBloqueo = 0;
        try
        {
            _bloqueo.Iniciar(seg);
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
        if (_modo == Modo.Reposo) return;
        var modo = _modo;
        _modo = Modo.Reposo;

        _sesion?.Terminar();
        _bloqueo.Detener();
        _cursor.Hide();
        _botonSesion.Text = "Iniciar sesión";
        _botonSesion.Enabled = _botonEmparejar.Enabled = _botonBloqueo.Enabled = true;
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
            Anotar($"Usuario 2: {s.ClicsU2} pulsaciones de botón. Clics descartados por coincidir: {s.Descartados}.");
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
