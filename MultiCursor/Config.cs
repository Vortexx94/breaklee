using System.Text.Json;

namespace MultiCursor;

/// <summary>Configuración guardada en %AppData%\MultiCursor\config.json.</summary>
internal sealed class Config
{
    /// <summary>Nombre estable (Raw Input) del mouse del usuario 2.</summary>
    public string? MouseU2 { get; set; }
    /// <summary>Nombre estable (Raw Input) del teclado del usuario 2.</summary>
    public string? TecladoU2 { get; set; }
    /// <summary>Pantalla del usuario 2 (Screen.DeviceName). Vacío: sin reparto de pantallas.</summary>
    public string? PantallaU2 { get; set; }
    /// <summary>"Mixto", "Multiplex" o "Switched".</summary>
    public string Modo { get; set; } = "Mixto";
    public int Version { get; set; }
    /// <summary>false: los teclados no se tocan; todos escriben en la ventana activa.</summary>
    public bool SepararTeclados { get; set; } = true;
    public double Sensibilidad { get; set; } = 1.0;
    public int SegundosLimite { get; set; } = 60;

    public static string Carpeta
    {
        get
        {
            string c = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MultiCursor");
            Directory.CreateDirectory(c);
            return c;
        }
    }

    private static string Ruta => Path.Combine(Carpeta, "config.json");

    private const int VersionActual = 4;

    /// <summary>
    /// Un mismo aparato USB aparece como varios dispositivos (un teclado Razer tiene tres).
    /// Se agrupan por fabricante y modelo para que todos vayan al mismo usuario.
    /// </summary>
    public static string Grupo(string? nombre)
    {
        if (string.IsNullOrEmpty(nombre)) return "";
        var m = System.Text.RegularExpressions.Regex.Match(nombre, "VID_[0-9A-F]{4}&PID_[0-9A-F]{4}",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Value.ToUpperInvariant() : nombre;
    }

    public bool EsDelUsuario2(string nombre)
    {
        string g = Grupo(nombre);
        return g.Length > 0 && (g == Grupo(MouseU2) || g == Grupo(TecladoU2));
    }

    public static Config Cargar()
    {
        try
        {
            if (File.Exists(Ruta))
            {
                var c = JsonSerializer.Deserialize<Config>(File.ReadAllText(Ruta)) ?? new Config();
                if (c.Version < VersionActual) c.Modo = "Mixto"; // el modo por defecto cambió en la 0.4
                c.Version = VersionActual;
                return c;
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new Config { Version = VersionActual };
    }

    public void Guardar()
    {
        try
        {
            File.WriteAllText(Ruta, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
