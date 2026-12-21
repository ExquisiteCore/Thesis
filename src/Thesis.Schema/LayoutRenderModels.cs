namespace Thesis.Schema;

public sealed class LayoutRenderConfig
{
    public string Engine { get; set; } = "libreoffice";
    public string? ProgId { get; set; }
    public string LibreOfficePath { get; set; } = "";
    /// <summary>Deprecated legacy field retained only for backward-compatible strict JSON deserialization. Ignored; PDF layout audit always uses the built-in .NET auditor.</summary>
    public string PythonPath { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 120;
    public int MaxPasses { get; set; } = 4;
}

public sealed class LayoutManifest
{
    public List<string> Headings { get; set; } = [];
    public List<LayoutHeadingEntry> HeadingEntries { get; set; } = [];
    public Dictionary<string, string> PageFormats { get; set; } = [];
    public Dictionary<string, HostBookmarkPage>? HostPages { get; set; }
}

public sealed class LayoutHeadingEntry
{
    public string Key { get; set; } = "";
    public string Text { get; set; } = "";
}

public sealed class LayoutFacts
{
    public int PageCount { get; set; }
    public Dictionary<string, string> TocPages { get; set; } = [];
    public List<string> Errors { get; set; } = [];
    public List<string> ReviewItems { get; set; } = [];
}
