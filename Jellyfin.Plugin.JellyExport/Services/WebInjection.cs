using System.Runtime.Loader;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyExport.Services;

/// <summary>What File Transformation hands to the callback.</summary>
public sealed class TransformationPayload
{
    public string? Contents { get; set; }
}

/// <summary>Adds export.js to the web UI through the File Transformation plugin, without touching files on disk.</summary>
public sealed class WebInjection(ILogger<WebInjection> logger) : IHostedService
{
    private const string Script = "JellyExport/ClientScript";

    /// <summary>Called by File Transformation for index.html. The URL is relative, so a base URL keeps working.</summary>
    public static string InjectScript(TransformationPayload payload)
    {
        var html = payload.Contents ?? string.Empty;
        var version = typeof(WebInjection).Assembly.GetName().Version;
        return html.Contains(Script, StringComparison.Ordinal)
            ? html
            : html.Replace("</body>", $"<script defer src=\"../{Script}?v={version}\"></script></body>", StringComparison.Ordinal);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Plugins live in separate load contexts, so File Transformation can only be reached by reflection.
        var register = AssemblyLoadContext.All
            .SelectMany(context => context.Assemblies)
            .FirstOrDefault(assembly => assembly.GetName().Name == "Jellyfin.Plugin.FileTransformation")
            ?.GetType("Jellyfin.Plugin.FileTransformation.PluginInterface")
            ?.GetMethod("RegisterTransformation");
        if (register is null)
        {
            logger.LogWarning("The File Transformation plugin is not installed, so the Export menu entry is missing.");
            return Task.CompletedTask;
        }

        var json = JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["id"] = "b1bd9ca0-c57d-45ba-a038-8b2b3c273f45",
            ["fileNamePattern"] = "index.html", // exactly this: other patterns are skipped once another plugin uses it
            ["callbackAssembly"] = typeof(WebInjection).Assembly.FullName,
            ["callbackClass"] = typeof(WebInjection).FullName,
            ["callbackMethod"] = nameof(InjectScript)
        });

        try
        {
            // The parameter is a Newtonsoft JObject; building it by reflection avoids the dependency.
            var payload = register.GetParameters()[0].ParameterType.GetMethod("Parse", [typeof(string)])!.Invoke(null, [json]);
            register.Invoke(null, [payload]);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Registering with File Transformation failed");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
