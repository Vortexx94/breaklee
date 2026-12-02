using System.Runtime.InteropServices;

namespace MultiCursor;

/// <summary>
/// Hooks de bajo nivel que descartan la entrada física (no inyectada) de mouse y teclado.
/// Los callbacks solo cuentan, anotan y devuelven: Windows quita el hook sin avisar si tardan.
/// Incluye un vigilante en otro hilo que mata el proceso si el bloqueo dura más de lo previsto,
/// aunque el hilo de la interfaz se quede colgado. Al morir el proceso, Windows quita los hooks.
///
/// Teclado a prueba de pérdidas: con ciertas ventanas activas (menú Inicio, barra de tareas,
/// programas elevados) Windows deja de entregar el teclado por Raw Input, aunque el hook sigue
/// viendo las teclas. Por eso cada tecla bloqueada queda apuntada hasta que Raw Input la confirma.
/// Si no la confirma a tiempo, se reinyecta tal cual y se entra en "paso directo": las teclas
/// dejan de bloquearse hasta que Raw Input vuelva a dar señales de vida.
/// </summary>
internal sealed class BloqueoEntrada : IDisposable
{
    public readonly record struct TeclaHook(uint Vk, uint Scan, bool Extendida, bool Arriba, long Momento);

    private const uint LLKHF_EXTENDED = 0x01;
    private const uint LLKHF_UP = 0x80;
    private const int EsperaRawMs = 60;
    private const int CaducidadMs = 1000;

    // Los delegados se guardan en campos para que el recolector de basura no los libere.
    private readonly Native.HookProc _procMouse;
    private readonly Native.HookProc _procTeclado;
    private IntPtr _hookMouse;
    private IntPtr _hookTeclado;
    private ManualResetEvent? _cancelarVigilante;

    // Todo esto se toca solo desde el hilo de la interfaz (hooks, Raw Input y temporizador).
    private readonly List<TeclaHook> _esperandoRaw = new();   // bloqueadas, sin confirmar por Raw Input
    private readonly List<TeclaHook> _rawAdelantado = new();  // Raw Input llegó antes que el hook
    private readonly List<TeclaHook> _pasadas = new();        // dejadas pasar en paso directo
    private readonly List<TeclaHook> _recuperadas = new();    // reinyectadas por no confirmarse
    // Teclas cuyo "abajo" llegó al sistema sin pasar por la sesión: su "arriba" debe ir igual,
    // o quedarían pulsadas para siempre.
    private readonly HashSet<uint> _abajoDirectas = new();

    public int MouseBloqueados;
    public int TeclasBloqueadas;
    public int MouseInyectados;
    public int TeclasInyectadas;
    public int TeclasRecuperadas;
    public int TeclasEnPasoDirecto;
    public int VecesPasoDirecto;

    // Diagnóstico (solo contadores y tiempos; nunca qué tecla es).
    public int RawAntesQueHook;          // WM_INPUT se procesó antes de que llegara el hook
    public int HookAntesQueRaw;          // el hook llegó primero y Raw Input confirmó a tiempo
    public long EsperaRawTotalMs;        // suma de esperas hook -> Raw Input (para la media)
    public long EsperaRawMaxMs;
    public int FalsosPositivos;          // tecla "recuperada" cuyo Raw Input sí llegó, pero tarde
    public long RetrasoFalsoPositivoMaxMs;
    public int SondeoTecladoEnCola;      // al entrar al hook, el WM_INPUT de teclado ya estaba en la cola
    public int SondeoOtroEnCola;         // había un WM_INPUT, pero de otro tipo (mouse)
    public int SondeoColaVacia;          // no había ningún WM_INPUT en la cola
    public int CtrlDeAltGr;              // Ctrl "fantasma" que Windows añade al pulsar AltGr
    public int RawSinHook;               // Raw Input de teclado que ningún evento del hook reclamó

    /// <summary>La distribución de teclado usa AltGr (se vio el Ctrl fantasma de Windows).</summary>
    public static volatile bool DistribucionConAltGr;

    /// <summary>
    /// Ctrl+Alt+Shift+Q visto por el hook. Complementa la detección por Raw Input, que no llega
    /// con el menú Inicio abierto. Se invoca dentro del hook: quien escucha debe aplazar el trabajo.
    /// </summary>
    public Action? EmergenciaDetectada;
    private bool _ctrlFisico, _altFisico, _shiftFisico;

    /// <summary>Si es true, las teclas bloqueadas que Raw Input no confirme se recuperan.</summary>
    public bool RecuperarTeclas;

    /// <summary>Raw Input no está entregando el teclado: las teclas pasan sin bloquear.</summary>
    public bool PasoDirecto { get; private set; }

    public bool Activo => _hookMouse != IntPtr.Zero || _hookTeclado != IntPtr.Zero;

    public BloqueoEntrada()
    {
        _procMouse = HookMouse;
        _procTeclado = HookTeclado;
    }

    /// <summary>Instala los hooks. Debe llamarse desde un hilo con bucle de mensajes.</summary>
    public void Iniciar(int segundosLimite, bool recuperarTeclas, bool bloquearTeclado = true)
    {
        if (Activo) return;
        MouseBloqueados = TeclasBloqueadas = MouseInyectados = TeclasInyectadas = 0;
        TeclasRecuperadas = TeclasEnPasoDirecto = VecesPasoDirecto = 0;
        RawAntesQueHook = HookAntesQueRaw = FalsosPositivos = CtrlDeAltGr = RawSinHook = 0;
        SondeoTecladoEnCola = SondeoOtroEnCola = SondeoColaVacia = 0;
        EsperaRawTotalMs = EsperaRawMaxMs = RetrasoFalsoPositivoMaxMs = 0;
        _ctrlFisico = _altFisico = _shiftFisico = false;
        RecuperarTeclas = recuperarTeclas;
        PasoDirecto = false;
        _esperandoRaw.Clear(); _rawAdelantado.Clear(); _pasadas.Clear(); _recuperadas.Clear(); _abajoDirectas.Clear();

        // Primero el vigilante: si algo falla después, el proceso termina solo.
        var cancelar = new ManualResetEvent(false);
        _cancelarVigilante = cancelar;
        int msLimite = (segundosLimite + 3) * 1000;
        new Thread(() =>
        {
            if (!cancelar.WaitOne(msLimite))
                Environment.Exit(2);
        })
        { IsBackground = true, Name = "VigilanteBloqueo" }.Start();

        IntPtr modulo = Native.GetModuleHandleW(null);
        _hookMouse = Native.SetWindowsHookExW(Native.WH_MOUSE_LL, _procMouse, modulo, 0);
        int errorMouse = Marshal.GetLastWin32Error();
        int errorTeclado = 0;
        if (bloquearTeclado)
        {
            _hookTeclado = Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, _procTeclado, modulo, 0);
            errorTeclado = Marshal.GetLastWin32Error();
        }

        if (_hookMouse == IntPtr.Zero || (bloquearTeclado && _hookTeclado == IntPtr.Zero))
        {
            Detener();
            throw new InvalidOperationException(
                $"No se pudieron instalar los hooks (error mouse {errorMouse}, teclado {errorTeclado}).");
        }
    }

    public void Detener()
    {
        if (_hookMouse != IntPtr.Zero) { Native.UnhookWindowsHookEx(_hookMouse); _hookMouse = IntPtr.Zero; }
        if (_hookTeclado != IntPtr.Zero) { Native.UnhookWindowsHookEx(_hookTeclado); _hookTeclado = IntPtr.Zero; }
        _cancelarVigilante?.Set();
        _cancelarVigilante = null;
    }

    private IntPtr HookMouse(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            uint flags = (uint)Marshal.ReadInt32(lParam, 12); // MSLLHOOKSTRUCT.flags
            if ((flags & Native.LLMHF_INJECTED) == 0)
            {
                MouseBloqueados++;
                return (IntPtr)1; // descartar el evento físico
            }
            MouseInyectados++;
        }
        return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    private IntPtr HookTeclado(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            uint flags = (uint)Marshal.ReadInt32(lParam, 8); // KBDLLHOOKSTRUCT.flags
            if ((flags & Native.LLKHF_INJECTED) == 0)
            {
                var tecla = new TeclaHook(
                    (uint)Marshal.ReadInt32(lParam, 0), (uint)Marshal.ReadInt32(lParam, 4),
                    (flags & LLKHF_EXTENDED) != 0, (flags & LLKHF_UP) != 0, Environment.TickCount64);

                // Salida de emergencia también desde el hook (funciona con el menú Inicio abierto).
                switch (tecla.Vk)
                {
                    case 0x11 or 0xA2 or 0xA3: _ctrlFisico = !tecla.Arriba; break;
                    case 0x12 or 0xA4 or 0xA5: _altFisico = !tecla.Arriba; break;
                    case 0x10 or 0xA0 or 0xA1: _shiftFisico = !tecla.Arriba; break;
                    case 0x51 when !tecla.Arriba && _ctrlFisico && _altFisico && _shiftFisico:
                        EmergenciaDetectada?.Invoke();
                        TeclasBloqueadas++;
                        return (IntPtr)1;
                }

                if (!RecuperarTeclas)
                {
                    TeclasBloqueadas++;
                    return (IntPtr)1;
                }

                // Raw Input ya la procesó: solo queda descartar la física.
                if (Quitar(_rawAdelantado, tecla.Scan, tecla.Arriba, out _))
                {
                    RawAntesQueHook++;
                    TeclasBloqueadas++;
                    return (IntPtr)1;
                }
                Sondear();
                if (PasoDirecto || (tecla.Arriba && _abajoDirectas.Contains(tecla.Scan)))
                {
                    if (tecla.Arriba) _abajoDirectas.Remove(tecla.Scan); else _abajoDirectas.Add(tecla.Scan);
                    TeclasEnPasoDirecto++;
                    _pasadas.Add(tecla);
                    return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
                }
                // Con distribuciones con AltGr, Windows fabrica un Ctrl izquierdo (código 0x21D)
                // delante del Alt derecho. No viene de ningún teclado, así que Raw Input nunca lo
                // confirma: se descarta sin esperar (al reinyectar el Alt derecho, Windows lo
                // vuelve a fabricar). Antes se tomaba por tecla perdida y disparaba el paso directo.
                if ((tecla.Scan & 0x200) != 0)
                {
                    CtrlDeAltGr++;
                    DistribucionConAltGr = true;
                    TeclasBloqueadas++;
                    return (IntPtr)1;
                }
                TeclasBloqueadas++;
                _esperandoRaw.Add(tecla);
                return (IntPtr)1;
            }
            TeclasInyectadas++;
        }
        return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    /// <summary>
    /// Diagnóstico: ¿el WM_INPUT de esta tecla ya está en la cola cuando se ejecuta el hook?
    /// Si lo está, el hook podría saber de qué teclado viene antes de decidir si bloquea.
    /// Solo mira (PM_NOREMOVE); no cambia el comportamiento.
    /// </summary>
    private void Sondear()
    {
        if (!Native.PeekMessageW(out var msg, IntPtr.Zero, Native.WM_INPUT, Native.WM_INPUT, Native.PM_NOREMOVE))
        {
            SondeoColaVacia++;
            return;
        }
        uint tam = (uint)Marshal.SizeOf<Native.RAWINPUTHEADER>();
        uint leido = Native.GetRawInputCabecera(msg.lParam, Native.RID_HEADER, out var cab, ref tam, tam);
        if (leido != unchecked((uint)-1) && cab.dwType == Native.RIM_TYPEKEYBOARD) SondeoTecladoEnCola++;
        else SondeoOtroEnCola++;
    }

    /// <summary>
    /// Avisar de una tecla física vista por Raw Input. Devuelve false si esa tecla ya llegó al
    /// sistema por otro camino (paso directo o recuperación) y no hay que volver a entregarla.
    /// </summary>
    public bool RawTecla(uint scan, bool arriba)
    {
        if (!RecuperarTeclas) return true;
        long ahora = Environment.TickCount64;
        if (Quitar(_pasadas, scan, arriba, out _))
        {
            PasoDirecto = false; // Raw Input vuelve a entregar el teclado
            return false;
        }
        if (Quitar(_recuperadas, scan, arriba, out var recuperada))
        {
            // Raw Input sí la entregó, solo que después del plazo: la recuperación se precipitó.
            // (Momento se reescribió al recuperarla, así que hay que sumar el plazo ya esperado.)
            FalsosPositivos++;
            RetrasoFalsoPositivoMaxMs = Math.Max(RetrasoFalsoPositivoMaxMs, ahora - recuperada.Momento + EsperaRawMs);
            PasoDirecto = false;
            return false;
        }
        if (Quitar(_esperandoRaw, scan, arriba, out var esperada))
        {
            long espera = ahora - esperada.Momento;
            HookAntesQueRaw++;
            EsperaRawTotalMs += espera;
            EsperaRawMaxMs = Math.Max(EsperaRawMaxMs, espera);
        }
        else
        {
            _rawAdelantado.Add(new TeclaHook(0, scan, false, arriba, ahora));
        }
        return true;
    }

    /// <summary>
    /// Llamar cada pocos milisegundos. Devuelve las teclas bloqueadas que Raw Input no confirmó:
    /// quien llama debe reinyectarlas. Devuelve null si no hay ninguna.
    /// </summary>
    public List<TeclaHook>? Revisar()
    {
        if (!RecuperarTeclas) return null;
        long ahora = Environment.TickCount64;
        List<TeclaHook>? perdidas = null;
        for (int i = 0; i < _esperandoRaw.Count; i++)
        {
            if (ahora - _esperandoRaw[i].Momento < EsperaRawMs) break; // están en orden de llegada
            (perdidas ??= new()).Add(_esperandoRaw[i]);
        }
        if (perdidas is not null)
        {
            _esperandoRaw.RemoveRange(0, perdidas.Count);
            foreach (var t in perdidas)
            {
                _recuperadas.Add(t with { Momento = ahora });
                if (t.Arriba) _abajoDirectas.Remove(t.Scan); else _abajoDirectas.Add(t.Scan);
            }
            TeclasRecuperadas += perdidas.Count;
            if (!PasoDirecto) VecesPasoDirecto++;
            PasoDirecto = true;
        }
        RawSinHook += _rawAdelantado.RemoveAll(t => ahora - t.Momento > CaducidadMs);
        _pasadas.RemoveAll(t => ahora - t.Momento > CaducidadMs);
        _recuperadas.RemoveAll(t => ahora - t.Momento > CaducidadMs);
        return perdidas;
    }

    private static bool Quitar(List<TeclaHook> lista, uint scan, bool arriba, out TeclaHook quitada)
    {
        quitada = default;
        for (int i = 0; i < lista.Count; i++)
        {
            if (lista[i].Scan == scan && lista[i].Arriba == arriba)
            {
                quitada = lista[i];
                lista.RemoveAt(i);
                return true;
            }
        }
        return false;
    }

    public void Dispose() => Detener();
}
