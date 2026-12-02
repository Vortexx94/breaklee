using System.Runtime.InteropServices;

namespace MultiCursor;

/// <summary>
/// Hooks de bajo nivel que descartan la entrada física (no inyectada) de mouse y teclado.
/// Los callbacks solo cuentan y devuelven: Windows quita el hook sin avisar si tardan.
/// Incluye un vigilante en otro hilo que mata el proceso si el bloqueo dura más de lo previsto,
/// aunque el hilo de la interfaz se quede colgado. Al morir el proceso, Windows quita los hooks.
/// </summary>
internal sealed class BloqueoEntrada : IDisposable
{
    // Los delegados se guardan en campos para que el recolector de basura no los libere.
    private readonly Native.HookProc _procMouse;
    private readonly Native.HookProc _procTeclado;
    private IntPtr _hookMouse;
    private IntPtr _hookTeclado;
    private ManualResetEvent? _cancelarVigilante;

    public int MouseBloqueados;
    public int TeclasBloqueadas;
    public int MouseInyectados;
    public int TeclasInyectadas;

    public bool Activo => _hookMouse != IntPtr.Zero || _hookTeclado != IntPtr.Zero;

    public BloqueoEntrada()
    {
        _procMouse = HookMouse;
        _procTeclado = HookTeclado;
    }

    /// <summary>Instala los hooks. Debe llamarse desde un hilo con bucle de mensajes.</summary>
    public void Iniciar(int segundosLimite)
    {
        if (Activo) return;
        MouseBloqueados = TeclasBloqueadas = MouseInyectados = TeclasInyectadas = 0;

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
        _hookTeclado = Native.SetWindowsHookExW(Native.WH_KEYBOARD_LL, _procTeclado, modulo, 0);
        int errorTeclado = Marshal.GetLastWin32Error();

        if (_hookMouse == IntPtr.Zero || _hookTeclado == IntPtr.Zero)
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
                TeclasBloqueadas++;
                return (IntPtr)1;
            }
            TeclasInyectadas++;
        }
        return Native.CallNextHookEx(IntPtr.Zero, nCode, wParam, lParam);
    }

    public void Dispose() => Detener();
}
