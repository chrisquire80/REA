using System.Text;
using System.Text.Json;

namespace SettleREA;

/// <summary>
/// Archiviazione locale delle configurazioni Bases in &lt;WorkspaceDir&gt;\.settle-bases\*.base.json,
/// completamente separata dai file Markdown delle note.
/// La lettura non crea directory né scrive file su disco.
/// </summary>
public sealed class BaseConfigStore
{
    public const string ConfigFolderName = ".settle-bases";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public string WorkspaceDir { get; }
    public string ConfigDir => Path.Combine(WorkspaceDir, ConfigFolderName);

    public BaseConfigStore(string workspaceDir)
    {
        WorkspaceDir = Path.GetFullPath(workspaceDir);
    }

    public List<BaseDefinition> LoadAllBases()
    {
        var result = new List<BaseDefinition>();
        if (!Directory.Exists(ConfigDir))
            return result;

        foreach (string file in Directory.EnumerateFiles(ConfigDir, "*.base.json", SearchOption.TopDirectoryOnly)
                     .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                string json = File.ReadAllText(file, Encoding.UTF8);
                var def = JsonSerializer.Deserialize<BaseDefinition>(json, JsonOptions);
                if (def is not null)
                {
                    if (string.IsNullOrWhiteSpace(def.Id))
                        def.Id = Path.GetFileName(file).Replace(".base.json", "", StringComparison.OrdinalIgnoreCase);
                    result.Add(def);
                }
            }
            catch
            {
                // Ignora file di vista corrotto senza cancellarlo né alterare le note.
            }
        }

        return result.OrderBy(b => b.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public string SaveBase(BaseDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (string.IsNullOrWhiteSpace(definition.Id))
            definition.Id = BaseTemplates.Slugify(definition.Name);

        string safeId = BaseTemplates.Slugify(definition.Id);
        definition.Id = safeId;

        string targetPath = Path.GetFullPath(Path.Combine(ConfigDir, $"{safeId}.base.json"));
        string normalizedConfigDir = Path.GetFullPath(ConfigDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!targetPath.StartsWith(normalizedConfigDir, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Percorso configurazione Base non valido.");

        string json = JsonSerializer.Serialize(definition, JsonOptions);
        byte[] bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
        SafeAtomicFileWriter.WriteAtomicBytes(targetPath, bytes);
        return targetPath;
    }

    public bool DeleteBaseConfig(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        string safeId = BaseTemplates.Slugify(id);
        string targetPath = Path.GetFullPath(Path.Combine(ConfigDir, $"{safeId}.base.json"));
        string normalizedConfigDir = Path.GetFullPath(ConfigDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!targetPath.StartsWith(normalizedConfigDir, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!File.Exists(targetPath))
            return false;

        File.Delete(targetPath);
        return true;
    }
}
