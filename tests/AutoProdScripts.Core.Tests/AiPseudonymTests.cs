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

    /// <summary>Выполняется в дочернем процессе; в обычном запуске проверять нечего.</summary>
    [Fact]
    public void ChildProcessCreatesPseudonym()
    {
        if (ChildProcesses.WaitForStart() is not { } directory)
            return;
        using var history = new AiHistoryStore(Path.Combine(directory, "ai-history.db"));
        using var key = new PseudonymKeyStore(Path.Combine(directory, "ai-pseudonym.key"), history).Open();
        ChildProcesses.Report(directory, new LocalPseudonymProvider(key).Create(PersonalKind.Phone, "+77000001122"));
    }

    [Fact]
    public async Task ProcessesShareOneKey()
    {
        var directory = Directory.CreateDirectory(Path.Combine(_box.Directory, "shared")).FullName;

        var results = await ChildProcesses.RunAsync(directory, $"{typeof(AiPseudonymTests).FullName}.{nameof(ChildProcessCreatesPseudonym)}", 3);

        Assert.StartsWith("PHONE_", Assert.Single(results.Distinct()));
    }

    [Fact]
    public void ResetGivesOtherKey()
    {
        Guid old;
        using (var key = Store().Open())
            old = key.Id;
        Store().Reset();
        using var next = Store().Open();
        Assert.NotEqual(old, next.Id);
        Assert.Equal(next.Id.ToString("N"), _box.History.PseudonymKeyId());
        using var again = Store().Open();
        Assert.Equal(next.Id, again.Id);
    }
}
