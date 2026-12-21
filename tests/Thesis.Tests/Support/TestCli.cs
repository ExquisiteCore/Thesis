namespace Thesis.Tests;

internal static partial class TestSupport
{
    internal static (int ExitCode, CliResult Result) RunCli(string[] args)
    {
        var output = new StringWriter();
        var exitCode = ThesisCli.Run(args, output, TextWriter.Null);
        return (exitCode, ThesisJson.Deserialize<CliResult>(output.ToString()));
    }

    internal static (int ExitCode, string Output) RunCliRaw(string[] args)
    {
        var output = new StringWriter();
        var exitCode = ThesisCli.Run(args, output, TextWriter.Null);
        return (exitCode, output.ToString());
    }
}
