using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using AutoProdScripts.Core.Ai;

namespace AutoProdScripts.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class AiPseudonymTests : IDisposable
{
    /// <summary>Только для дочернего процесса из <see cref="ProcessesShareOneKey"/>.</summary>
    private const string ChildVariable = "APS_TEST_PSEUDONYM_DIR";

    private readonly AiSandbox _box = new();

    private string KeyPath => Path.Combine(_box.Directory, "ai-pseudonym.key");

    public void Dispose() => _box.Dispose();

    private PseudonymKeyStore Store() => new(KeyPath, _box.History);

    private static PseudonymKey TestKey() => new(1, Guid.Empty, Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());

    [Theory]
    [InlineData(PersonalKind.Iin, "900101300123", "IIN")]
    [InlineData(PersonalKind.Phone, "+77000001122", "PHONE")]
    [InlineData(PersonalKind.Email, "Test@example.kz", "EMAIL")]
    [InlineData(PersonalKind.Person, "Выдуманов Тест Примерович", "PERSON")]
    public void MatchesIndependentCalculation(PersonalKind kind, string value, string prefix)
    {
        using var key = TestKey();
        var provider = new LocalPseudonymProvider(key);

        // Тот же расчёт, записанный иначе: длины и части вручную, Base32 — по битовой строке.
        var input = new List<byte>();
        foreach (var part in new[] { "1", prefix, value })
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            input.AddRange([0, 0, (byte)(bytes.Length >> 8), (byte)bytes.Length, .. bytes]);
        }

        var hash = new HMACSHA256(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray()).ComputeHash(input.ToArray());
        var bits = "00" + string.Concat(hash.Take(16).Select(b => Convert.ToString(b, 2).PadLeft(8, '0')));
        var expected = string.Concat(bits.Chunk(5).Select(c => "0123456789ABCDEFGHJKMNPQRSTVWXYZ"[Convert.ToInt32(new string(c), 2)]));

        Assert.Equal($"{prefix}_{expected}", provider.Create(kind, value));
        Assert.Equal((1, 1), (provider.AlgorithmVersion, provider.KeyVersion));
        Assert.Throws<ArgumentOutOfRangeException>(() => provider.Create(PersonalKind.Other, value));
    }

    [Fact]
    public void ReferencePseudonymsDoNotChange()
    {
        using var key = TestKey();
        var provider = new LocalPseudonymProvider(key);

        // Записанные однажды значения: изменение формата сделало бы старые псевдонимы чужими.
        Assert.Equal("IIN_3091RBWWHKDK9S18THMQRFJ1EQ", provider.Create(PersonalKind.Iin, "900101300123"));
        Assert.Equal("PERSON_26QHPSZQGK1ZJYF6S1RT0GECY9", provider.Create(PersonalKind.Person, "Выдуманов Тест Примерович"));
    }

    [Theory]
    [InlineData(PersonalKind.Phone, "8 (700) 000-11-22", "+77000001122")]
    [InlineData(PersonalKind.Phone, "+7 700 000 11 22", "+77000001122")]
    [InlineData(PersonalKind.Phone, 77000001122L, "+77000001122")]
    [InlineData(PersonalKind.Phone, "700 000 11 22", null)]
    [InlineData(PersonalKind.Phone, "+1 700 000 11 22", null)]
    [InlineData(PersonalKind.Phone, "8 700 000 11 22 доб. 5", null)]
    [InlineData(PersonalKind.Phone, "87000001122, 87000001133", null)]
    [InlineData(PersonalKind.Email, "  Test.User@Example.KZ ", "Test.User@example.kz")]
    [InlineData(PersonalKind.Email, "a@b.kz; c@d.kz", null)]
    [InlineData(PersonalKind.Email, "почта: a@b.kz", null)]
    [InlineData(PersonalKind.Person, " Выдуманов   Тест\tПримерович ", "Выдуманов Тест Примерович")]
    [InlineData(PersonalKind.Person, "Выдуманов Тест Пример ұлы", "Выдуманов Тест Пример ұлы")]
    [InlineData(PersonalKind.Person, "Семёнов Пётр Ильич", "Семёнов Пётр Ильич")]
    [InlineData(PersonalKind.Person, "Выдуманов", null)]
    [InlineData(PersonalKind.Person, "Выдуманов Т. П.", null)]
    [InlineData(PersonalKind.Person, "пациент Выдуманов Тест Примерович", null)]
    [InlineData(PersonalKind.Iin, "123456789012", null)]
    [InlineData(PersonalKind.Other, "что угодно", null)]
    public void ValuesAreNormalized(PersonalKind kind, object value, string? expected) =>
        Assert.Equal(expected, ValueNormalizer.Normalize(kind, value));

    [Fact]
    public void IinIsNormalized()
    {
        var iin = AiPeopleDatabases.Iin;
        var zero = AiPeopleDatabases.ZeroIin;

        Assert.Equal(iin, ValueNormalizer.Normalize(PersonalKind.Iin, $" {iin[..6]} {iin[6..9]}-{iin[9..]} "));
        Assert.Equal(zero, ValueNormalizer.Normalize(PersonalKind.Iin, long.Parse(zero)));
        // В текстовой колонке потерянный ноль не восстанавливается.
        Assert.Null(ValueNormalizer.Normalize(PersonalKind.Iin, zero[1..]));
        Assert.Equal(ValueNormalizer.Normalize(PersonalKind.Person, "Семенов Пётр Ильич"),
            ValueNormalizer.Normalize(PersonalKind.Person, "Семенов Пётр Ильич".Normalize(NormalizationForm.FormD)));
    }

    [Fact]
    public void KeyIsKeptEncryptedAndPrivate()
    {
        byte[] secret;
        Guid id;
        using (var key = Store().Open())
        {
            secret = key.Secret.ToArray();
            id = key.Id;
        }

        using (var again = Store().Open())
            Assert.Equal((id, Convert.ToHexString(secret)), (again.Id, Convert.ToHexString(again.Secret)));

        Assert.True(File.ReadAllBytes(KeyPath).AsSpan().IndexOf(secret) < 0);
        Assert.Equal(id.ToString("N"), _box.History.PseudonymKeyId());
        Assert.Empty(Directory.GetFiles(_box.Directory, "*.tmp"));

        var security = new FileInfo(KeyPath).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        using var user = WindowsIdentity.GetCurrent();
        var allowed = new[] { user.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) };
        Assert.All(security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
            rule => Assert.Contains(rule.IdentityReference, allowed));

        var files = new[] { "", "-wal" }.Select(s => ReadShared(_box.HistoryPath + s));
        Assert.All(files, bytes => Assert.True(bytes.AsSpan().IndexOf(secret) < 0));
    }

    private static byte[] ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var copy = new MemoryStream();
        file.CopyTo(copy);
        return copy.ToArray();
    }

    [Fact]
    public void DisposedKeyIsUnusable()
    {
        var key = TestKey();
        key.Dispose();
        Assert.Throws<ObjectDisposedException>(() => key.Secret.Length);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("damaged")]
    [InlineData("other")]
    public void LostKeyIsNotReplaced(string how)
    {
        Store().Open().Dispose();
        var bytes = File.ReadAllBytes(KeyPath);
        switch (how)
        {
            case "missing":
                File.Delete(KeyPath);
                break;
            case "empty":
                File.WriteAllBytes(KeyPath, []);
                break;
            case "damaged":
                bytes[^10] ^= 0xFF;
                File.WriteAllBytes(KeyPath, bytes);
                break;
            default:
                // Исправный ключ, но не тот, которым созданы прежние псевдонимы.
                File.Delete(KeyPath);
                using (var other = new AiSandbox())
                    new PseudonymKeyStore(KeyPath, other.History).Open().Dispose();
                break;
        }

        // Очистка истории вызовов не должна позволить создать новый ключ.
        _box.History.ClearCalls();
        var before = File.Exists(KeyPath) ? File.ReadAllBytes(KeyPath) : null;
        var error = Assert.Throws<PseudonymKeyUnavailableException>(() => Store().Open());

        Assert.Equal("pseudonym_key_unavailable", error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(before, File.Exists(KeyPath) ? File.ReadAllBytes(KeyPath) : null);
    }

    /// <summary>Дочерний процесс: ждёт общего сигнала и записывает псевдоним. В обычном запуске проверять нечего.</summary>
    [Fact]
    public void ChildProcessCreatesPseudonym()
    {
        if (Environment.GetEnvironmentVariable(ChildVariable) is not { Length: > 0 } directory)
            return;
        using var history = new AiHistoryStore(Path.Combine(directory, "ai-history.db"));
        File.WriteAllText(Path.Combine(directory, Environment.ProcessId + ".ready"), "");
        for (var i = 0; i < 1500 && !File.Exists(Path.Combine(directory, "go")); i++)
            Thread.Sleep(20);
        using var key = new PseudonymKeyStore(Path.Combine(directory, "ai-pseudonym.key"), history).Open();
        File.WriteAllText(Path.Combine(directory, Environment.ProcessId + ".result"),
            new LocalPseudonymProvider(key).Create(PersonalKind.Phone, "+77000001122"));
    }

    [Fact]
    public async Task ProcessesShareOneKey()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_box.Directory, "shared")).FullName;
        var processes = Enumerable.Range(0, 3).Select(_ =>
        {
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var argument in new[]
                     {
                         "vstest", typeof(AiPseudonymTests).Assembly.Location,
                         $"/Tests:{typeof(AiPseudonymTests).FullName}.{nameof(ChildProcessCreatesPseudonym)}"
                     })
                start.ArgumentList.Add(argument);
            start.Environment[ChildVariable] = directory;
            return Process.Start(start)!;
        }).ToList();
        try
        {
            var output = processes.Select(p => p.StandardOutput.ReadToEndAsync()).ToList();
            var errors = processes.Select(p => p.StandardError.ReadToEndAsync()).ToList();
            for (var i = 0; i < 1500 && Directory.GetFiles(directory, "*.ready").Length < 3 && !processes.Any(p => p.HasExited); i++)
                await Task.Delay(20);
            File.WriteAllText(Path.Combine(directory, "go"), "");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await Task.WhenAll(processes.Select(p => p.WaitForExitAsync(timeout.Token)));

            Assert.True(processes.All(p => p.ExitCode == 0), string.Join('\n', await Task.WhenAll(output.Concat(errors))));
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
        Assert.Equal(3, results.Count);
        Assert.StartsWith("PHONE_", Assert.Single(results.Distinct()));
    }
}
