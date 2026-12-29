using System.Runtime.Versioning;
using System.Text.Json;
using AutoProdScripts.Core.Ai;
using AutoProdScripts.Core.Connections;
using AutoProdScripts.McpServer;

[assembly: SupportedOSPlatform("windows")]

// Только для тестов: тот же сервер, но с папкой данных из аргумента. В рабочем сервере такой возможности нет.
if (args is [AiConfirmProtocol.Argument])
    return FakeWindow.Run();
if (args is ["--folders"])
{
    var current = McpSettings.ForCurrentUser();
    Console.WriteLine(JsonSerializer.Serialize(new[] { current.DataDirectory, current.LocalDirectory, current.ConfirmExe }));
    return 0;
}

return await McpApp.RunAsync(() => new McpSettings(args[0], args[0], args[1], new NoSecrets()));

internal sealed class NoSecrets : ISecretStore
{
    public bool TrySave(string key, string secret) => false;
    public string? Load(string key) => null;
    public void Delete(string key) { }
}

/// <summary>Подставное окно: ответ зависит от пометки в тексте запроса.</summary>
internal static class FakeWindow
{
    public static int Run()
    {
        using var output = Console.OpenStandardOutput();
        if (AiConfirmProtocol.ReadRequest(Console.OpenStandardInput()) is not { } request)
            return 2;
        if (Environment.GetEnvironmentVariable("APS_TEST_FAKE_WINDOW") is { Length: > 0 } directory)
        {
            File.WriteAllText(Path.Combine(directory, Environment.ProcessId + ".window"), JsonSerializer.Serialize(new
            {
                Command = Environment.CommandLine,
                Runtime = Environment.GetEnvironmentVariable("DOTNET_TEST_SETTING"),
                Values = request.Parameters.Select(p => p.Value)
            }));
        }

        bool Has(string mark) => request.Sql.Contains($"/*{mark}*/");
        if (Has("hang"))
            Thread.Sleep(Timeout.Infinite);
        if (Has("garbage"))
            output.Write("Allowed\n"u8);
        else if (Has("flood"))
            output.Write(new byte[100_000]);
        else if (!Has("silent"))
            AiConfirmProtocol.WriteAnswer(output, Has("other") ? Guid.NewGuid() : request.Id, Has("deny") ? AiConfirmAnswer.Denied : AiConfirmAnswer.Allowed);
        return Has("code") ? 3 : 0;
    }
}
