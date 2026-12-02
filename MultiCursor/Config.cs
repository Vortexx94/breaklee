using System.Text.Json;

namespace MultiCursor;

/// <summary>Configuración guardada en %AppData%\MultiCursor\config.json.</summary>
internal sealed class Config
{
    /// <summary>Nombre estable (Raw Input) del mouse del usuario 2.</summary>
    public string? MouseU2 { get; set; }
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

    public static Config Cargar()
    {
        try
        {
            if (File.Exists(Ruta))
                return JsonSerializer.Deserialize<Config>(File.ReadAllText(Ruta)) ?? new Config();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new Config();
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
