using System.Diagnostics;

namespace AutoProdScripts.Core.Tests;

/// <summary>Запускает один и тот же тест в нескольких процессах сразу: они ждут общего сигнала и пишут итог в папку.</summary>
internal static class ChildProcesses
{
    private const string Variable = "APS_TEST_CHILD_DIR";

    /// <returns>null — это обычный запуск тестов, а не дочерний процесс.</returns>
    public static string? WaitForStart()
    {
        if (Environment.GetEnvironmentVariable(Variable) is not { Length: > 0 } directory)
            return null;
        File.WriteAllText(Path.Combine(directory, Environment.ProcessId + ".ready"), "");
        for (var i = 0; i < 1500 && !File.Exists(Path.Combine(directory, "go")); i++)
            Thread.Sleep(20);
        return directory;
    }

    public static void Report(string directory, string result) =>
        File.WriteAllText(Path.Combine(directory, Environment.ProcessId + ".result"), result);

    public static async Task<IReadOnlyList<string>> RunAsync(string directory, string test, int count)
    {
        var processes = Enumerable.Range(0, count).Select(_ =>
        {
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var argument in new[] { "vstest", typeof(ChildProcesses).Assembly.Location, "/Tests:" + test })
                start.ArgumentList.Add(argument);
            start.Environment[Variable] = directory;
            return Process.Start(start)!;
        }).ToList();
        try
        {
            var output = processes.SelectMany(p => new[] { p.StandardOutput.ReadToEndAsync(), p.StandardError.ReadToEndAsync() }).ToList();
            for (var i = 0; i < 1500 && Directory.GetFiles(directory, "*.ready").Length < count && !processes.Any(p => p.HasExited); i++)
                await Task.Delay(20);
            File.WriteAllText(Path.Combine(directory, "go"), "");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await Task.WhenAll(processes.Select(p => p.WaitForExitAsync(timeout.Token)));
            Assert.True(processes.All(p => p.ExitCode == 0), string.Join('\n', await Task.WhenAll(output)));
        }
        finally
        {
            foreach (var process in processes)
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                process.Dispose();
            }
        }

        var results = Directory.GetFiles(directory, "*.result").Select(File.ReadAllText).ToList();
        Assert.Equal(count, results.Count);
        return results;
    }
}
