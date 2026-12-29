using System.ComponentModel;
using System.Diagnostics;
using AutoProdScripts.Core.Ai;

namespace AutoProdScripts.McpServer;

/// <summary>
/// Спрашивает пользователя окном приложения в отдельном процессе. Клиенту MCP вопрос не передаётся:
/// он мог бы ответить за пользователя. Запрос со значениями идёт только через STDIN.
/// </summary>
internal sealed class ProcessConfirmation(string exe) : IAiConfirmation
{
    private const int MaxAnswerBytes = 4096;

    public async Task<AiConfirmAnswer> AskAsync(AiConfirmRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(exe))
            return AiConfirmAnswer.Unavailable;
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(AiConfirmProtocol.Argument);
        // Окружение задал клиент MCP: через настройки .NET в окно можно было бы подгрузить чужой код.
        foreach (var name in start.Environment.Keys.Where(IsRuntimeSetting).ToList())
            start.Environment.Remove(name);

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception)
        {
            return AiConfirmAnswer.Unavailable;
        }

        try
        {
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancellationToken);
            // В потоке пула: запись ждёт, если окно не читает.
            var write = Task.Run(() =>
            {
                using var input = process.StandardInput.BaseStream;
                AiConfirmProtocol.WriteRequest(input, request);
            }, cancellationToken);
            await write.WaitAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[MaxAnswerBytes + 1];
            var length = await process.StandardOutput.BaseStream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken)
                .ConfigureAwait(false);
            if (length > MaxAnswerBytes)
                return AiConfirmAnswer.Unavailable;
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            return process.ExitCode == 0
                ? AiConfirmProtocol.ReadAnswer(new MemoryStream(buffer, 0, length), request.Id)
                : AiConfirmAnswer.Unavailable;
        }
        catch (IOException)
        {
            // Окно закрылось, не дочитав вопрос.
            return AiConfirmAnswer.Unavailable;
        }
        finally
        {
            Stop(process);
        }
    }

    private static bool IsRuntimeSetting(string name) =>
        new[] { "DOTNET_", "COMPlus_", "CORECLR_", "COR_" }.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Уже завершился.
        }
    }
}
