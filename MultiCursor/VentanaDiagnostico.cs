using System.Runtime.InteropServices;

namespace MultiCursor;

/// <summary>
/// Pasos 1 y 2 del plan:
///  1. Mostrar qué dispositivo físico (mouse o teclado) genera cada evento, usando Raw Input.
///  2. Probar si WM_INPUT sigue llegando mientras los hooks de bajo nivel bloquean la entrada.
/// Salida de emergencia: Ctrl+Alt+Shift+Q, detectada desde Raw Input.
/// </summary>
internal sealed class VentanaDiagnostico : Form
{
    private sealed class Dispositivo
    {
        public required string Etiqueta;
        public required string Tipo;
        public required string Nombre;
        public long Eventos;
        public long EventosEnBloqueo;
        public string Ultimo = "";
        public bool Absoluto;
        public DateTime UltimaVez;
    }

    private readonly Dictionary<IntPtr, Dispositivo> _dispositivos = new();
    private readonly BloqueoEntrada _bloqueo = new();
    private readonly string _rutaRegistro = Path.Combine(AppContext.BaseDirectory, "multicursor-registro.txt");

    private readonly ListView _lista = new();
    private readonly TextBox _registro = new();
    private readonly Button _botonBloqueo = new();
    private readonly NumericUpDown _segundos = new();
    private readonly Label _estado = new();
    private readonly System.Windows.Forms.Timer _refresco = new() { Interval = 250 };
    private readonly System.Windows.Forms.Timer _finBloqueo = new();

    private int _numMouse, _numTeclado;
    private bool _ctrl, _alt, _shift;
    private long _rawMouseEnBloqueo, _rawTeclasEnBloqueo;
    private DateTime _finPrevisto;

    public VentanaDiagnostico()
    {
        Text = "MultiCursor: diagnóstico de dispositivos";
        ClientSize = new Size(900, 560);
        StartPosition = FormStartPosition.CenterScreen;

        var arriba = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 44, Padding = new Padding(6) };
        _botonBloqueo.Text = "Probar bloqueo";
        _botonBloqueo.AutoSize = true;
        _botonBloqueo.Click += (_, _) => IniciarPruebaBloqueo();
        _segundos.Minimum = 3; _segundos.Maximum = 60; _segundos.Value = 10; _segundos.Width = 55;
        _estado.AutoSize = true;
        _estado.Margin = new Padding(12, 7, 0, 0);
        _estado.Text = "Mueve cada mouse y pulsa teclas en cada teclado. Emergencia: Ctrl+Alt+Shift+Q.";
        arriba.Controls.Add(_botonBloqueo);
        arriba.Controls.Add(_segundos);
        arriba.Controls.Add(new Label { Text = "segundos", AutoSize = true, Margin = new Padding(0, 7, 0, 0) });
        arriba.Controls.Add(_estado);

        _lista.Dock = DockStyle.Fill;
        _lista.View = View.Details;
        _lista.FullRowSelect = true;
        _lista.Columns.Add("Dispositivo", 100);
        _lista.Columns.Add("Tipo", 70);
        _lista.Columns.Add("Eventos", 80);
        _lista.Columns.Add("Último", 170);
        _lista.Columns.Add("Nombre de dispositivo (estable)", 460);

        _registro.Dock = DockStyle.Bottom;
        _registro.Height = 220;
        _registro.Multiline = true;
        _registro.ReadOnly = true;
        _registro.ScrollBars = ScrollBars.Vertical;
        _registro.Font = new Font("Consolas", 9f);

        Controls.Add(_lista);
        Controls.Add(_registro);
        Controls.Add(arriba);

        _refresco.Tick += (_, _) => RefrescarLista();
        _finBloqueo.Tick += (_, _) => TerminarPruebaBloqueo("tiempo cumplido");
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
        _refresco.Start();
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _bloqueo.Dispose();
        Anotar("--- Fin. Resumen de dispositivos que generaron eventos:");
        foreach (var d in _dispositivos.Values)
            Anotar($"    {d.Etiqueta}: {d.Eventos} eventos | {d.Nombre}");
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

            if (cab.dwType == Native.RIM_TYPEMOUSE)
            {
                var mouse = Marshal.PtrToStructure<Native.RAWMOUSE>(datos);
                var d = ObtenerDispositivo(cab.hDevice, esMouse: true);
                Contar(d, ref _rawMouseEnBloqueo, cab.hDevice);
                d.Absoluto = (mouse.usFlags & Native.MOUSE_MOVE_ABSOLUTE) != 0;
                if (mouse.usButtonFlags != 0)
                {
                    d.Ultimo = DescribirBotones(mouse.usButtonFlags);
                    if (!_bloqueo.Activo) Anotar($"{d.Etiqueta}: {d.Ultimo}");
                }
                else
                {
                    d.Ultimo = $"mover ({mouse.lLastX}, {mouse.lLastY}){(d.Absoluto ? " abs" : "")}";
                }
            }
            else if (cab.dwType == Native.RIM_TYPEKEYBOARD)
            {
                var tecla = Marshal.PtrToStructure<Native.RAWKEYBOARD>(datos);
                var d = ObtenerDispositivo(cab.hDevice, esMouse: false);
                Contar(d, ref _rawTeclasEnBloqueo, cab.hDevice);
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
                        break;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private void Contar(Dispositivo d, ref long contadorBloqueo, IntPtr hDevice)
    {
        d.Eventos++;
        d.UltimaVez = DateTime.Now;
        // hDevice == 0 son eventos inyectados (SendInput), no cuentan como físicos.
        if (_bloqueo.Activo && hDevice != IntPtr.Zero)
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
        };
        _dispositivos[hDevice] = d;
        Anotar($"Nuevo dispositivo activo -> {d.Etiqueta}: {nombre}");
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

    // ---------------------------------------------------------------- Prueba de bloqueo

    private void IniciarPruebaBloqueo()
    {
        int seg = (int)_segundos.Value;
        var respuesta = MessageBox.Show(this,
            $"Durante {seg} segundos el mouse y el teclado NO responderán.\n\n" +
            "Mientras tanto, mueve los dos mouse y pulsa teclas en los dos teclados.\n\n" +
            "Para cortar antes: Ctrl+Alt+Shift+Q.\n" +
            $"Si algo falla, la aplicación se cierra sola a los {seg + 3} segundos " +
            "(y Ctrl+Alt+Supr siempre funciona).",
            "Prueba de bloqueo", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning);
        if (respuesta != DialogResult.OK) return;

        _rawMouseEnBloqueo = _rawTeclasEnBloqueo = 0;
        foreach (var d in _dispositivos.Values) d.EventosEnBloqueo = 0;
        try
        {
            _bloqueo.Iniciar(seg);
        }
        catch (Exception ex)
        {
            Anotar("ERROR: " + ex.Message);
            return;
        }
        _finPrevisto = DateTime.Now.AddSeconds(seg);
        _finBloqueo.Interval = seg * 1000;
        _finBloqueo.Start();
        _botonBloqueo.Enabled = false;
        Anotar($"=== Bloqueo iniciado ({seg} s) ===");
    }

    private void TerminarPruebaBloqueo(string motivo)
    {
        _finBloqueo.Stop();
        if (!_bloqueo.Activo) return;
        _bloqueo.Detener();
        _botonBloqueo.Enabled = true;
        _estado.Text = "Bloqueo terminado. Mira el resultado abajo.";

        Anotar($"=== Bloqueo terminado ({motivo}) ===");
        Anotar($"Hook bloqueó:        {_bloqueo.MouseBloqueados} eventos de mouse, {_bloqueo.TeclasBloqueadas} de teclado.");
        Anotar($"Raw Input recibió:   {_rawMouseEnBloqueo} eventos de mouse, {_rawTeclasEnBloqueo} de teclado (físicos).");
        foreach (var d in _dispositivos.Values.Where(d => d.EventosEnBloqueo > 0))
            Anotar($"    {d.Etiqueta}: {d.EventosEnBloqueo} eventos durante el bloqueo");

        Anotar(Veredicto("mouse", _bloqueo.MouseBloqueados, _rawMouseEnBloqueo));
        Anotar(Veredicto("teclado", _bloqueo.TeclasBloqueadas, _rawTeclasEnBloqueo));
    }

    private static string Veredicto(string que, long bloqueados, long raw)
    {
        if (bloqueados == 0) return $"RESULTADO {que}: sin datos (no hubo actividad durante el bloqueo).";
        if (raw == 0) return $"RESULTADO {que}: MAL. El hook bloqueó eventos pero Raw Input no recibió ninguno.";
        return $"RESULTADO {que}: BIEN. Raw Input sigue llegando con el hook bloqueando.";
    }

    private void SalidaDeEmergencia()
    {
        if (_bloqueo.Activo)
        {
            TerminarPruebaBloqueo("salida de emergencia");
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
        if (_bloqueo.Activo)
        {
            double quedan = Math.Max(0, (_finPrevisto - DateTime.Now).TotalSeconds);
            _estado.Text = $"BLOQUEANDO. Quedan {quedan:0} s. Emergencia: Ctrl+Alt+Shift+Q.";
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
            Poner(item, 1, d.Tipo);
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
