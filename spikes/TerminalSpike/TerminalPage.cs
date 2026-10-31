using System.Reflection;

namespace TerminalSpike;

/// <summary>Builds the self-contained terminal page by inlining the embedded xterm.js assets.</summary>
internal static class TerminalPage
{
    public static string Build()
    {
        // Script bodies are inlined into <script> tags; "</script" inside them would end the tag early.
        static string Script(string name) => Read(name).Replace("</script", "<\\/script", StringComparison.OrdinalIgnoreCase);

        return Read("web/index.html")
            .Replace("/*XTERM_CSS*/", Read("web/xterm.css"), StringComparison.Ordinal)
            .Replace("/*XTERM_JS*/", Script("web/xterm.js"), StringComparison.Ordinal)
            .Replace("/*ADDON_FIT_JS*/", Script("web/addon-fit.js"), StringComparison.Ordinal)
            .Replace("/*ADDON_UNICODE11_JS*/", Script("web/addon-unicode11.js"), StringComparison.Ordinal)
            .Replace("/*ADDON_WEBGL_JS*/", Script("web/addon-webgl.js"), StringComparison.Ordinal)
            .Replace("/*TERMINAL_JS*/", Script("web/terminal.js"), StringComparison.Ordinal);
    }

    private static string Read(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource '{name}' not found.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
