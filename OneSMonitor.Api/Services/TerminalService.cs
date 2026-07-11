using System.Diagnostics;
using System.Text.Json;

namespace OneSMonitor.Api.Services;

public interface ITerminalService
{
    Task<string> ExecuteCommandAsync(string command, string shell, CancellationToken ct);
    Task<List<SavedScript>> GetScriptsAsync();
    Task SaveScriptAsync(SavedScript script);
    Task DeleteScriptAsync(string name);
}

public record SavedScript(string Name, string Content, string Shell, DateTime LastUsed);

public class TerminalService(ILogger<TerminalService> logger) : ITerminalService
{
    private const string ScriptsFile = "terminal_scripts.json";

    public async Task<string> ExecuteCommandAsync(string command, string shell, CancellationToken ct)
    {
        var fileName = shell.ToLower() == "powershell" ? "powershell.exe" : "cmd.exe";
        var arguments = shell.ToLower() == "powershell" 
            ? $"-NoProfile -NonInteractive -Command \"{command.Replace("\"", "\\\"")}\"" 
            : $"/c \"{command}\"";

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = AppDomain.CurrentDomain.BaseDirectory
        };

        using var process = new Process { StartInfo = startInfo };
        
        var output = new System.Text.StringBuilder();
        process.OutputDataReceived += (s, e) => { if (e.Data != null) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (s, e) => { if (e.Data != null) output.AppendLine($"ERROR: {e.Data}"); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        await process.WaitForExitAsync(ct);
        
        return output.ToString();
    }

    public async Task<List<SavedScript>> GetScriptsAsync()
    {
        if (!File.Exists(ScriptsFile)) return [];
        try
        {
            var json = await File.ReadAllTextAsync(ScriptsFile);
            return JsonSerializer.Deserialize<List<SavedScript>>(json) ?? [];
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Ошибка чтения скриптов");
            return [];
        }
    }

    public async Task SaveScriptAsync(SavedScript script)
    {
        var scripts = await GetScriptsAsync();
        var existing = scripts.FirstOrDefault(s => s.Name.Equals(script.Name, StringComparison.OrdinalIgnoreCase));
        if (existing != null) scripts.Remove(existing);
        
        scripts.Add(script with { LastUsed = DateTime.Now });
        await File.WriteAllTextAsync(ScriptsFile, JsonSerializer.Serialize(scripts, new JsonSerializerOptions { WriteIndented = true }));
    }

    public async Task DeleteScriptAsync(string name)
    {
        var scripts = await GetScriptsAsync();
        var script = scripts.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (script != null)
        {
            scripts.Remove(script);
            await File.WriteAllTextAsync(ScriptsFile, JsonSerializer.Serialize(scripts, new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}
