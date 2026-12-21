using Thesis.Application;
using Thesis.Host;
using Thesis.Schema;

namespace Thesis.Cli;

internal static class DoctorCommand
{
    public static CliResult Execute(string[] args)
    {
        var options = new CommandOptions(args, "--render-config");
        var config = RenderConfiguration.Load(options.Path("--render-config"));
        if (config.Engine == "libreoffice") ExternalProcessRunner.Run(config.LibreOfficePath, ["--version"], AppContext.BaseDirectory, config.TimeoutSeconds);
        else if (OperatingSystem.IsWindows() && !WpsComAutomationHost.IsHostRegistered(config.Engine, config.ProgId, out _))
            throw new ArgumentException("No requested Office COM host is registered.");
        var legacyNote = string.IsNullOrWhiteSpace(config.PythonPath) ? "" : " (legacy pythonPath ignored)";
        return new CliResult { Status = "success", Diagnostics = [new Diagnostic { Severity = "info", Code = "environment_ready",
            Message = $"Engine={config.Engine}; PDF audit=managed .NET{legacyNote}. Template fonts still need verification on the rendering host." }] };
    }
}
