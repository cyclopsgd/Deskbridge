using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Deskbridge.Core.Interfaces;
using Deskbridge.Core.Models;
using Serilog;

namespace Deskbridge.Core.Services;

/// <summary>
/// Phase 6 Plan 06-04 (SEC-01, Pattern 6, T-06-03) implementation of
/// <see cref="IMasterPasswordService"/>.
///
/// <para>Algorithm: <see cref="Rfc2898DeriveBytes.Pbkdf2(string, byte[], int, HashAlgorithmName, int)"/>
/// with <c>Iterations = 600_000</c> (OWASP 2023 guidance for PBKDF2-HMAC-SHA256),
/// <c>SaltBytes = 32</c>, <c>KeyBytes = 32</c>, <see cref="HashAlgorithmName.SHA256"/>.
/// Storage envelope: <c>v1.&lt;base64 salt&gt;.&lt;base64 key&gt;</c>. The version prefix
/// reserves shape for a future algorithm bump (e.g. Argon2id).</para>
///
/// <para>Verification uses <see cref="CryptographicOperations.FixedTimeEquals"/> —
/// any non-constant-time comparison would leak the PBKDF2 output one byte at a time
/// through a timing side channel (T-06-03).</para>
///
/// <para>Project constraint: SecureString is banned (CLAUDE.md — DE0001). Passwords
/// live as plain <see cref="string"/> for the duration of the hash/verify call and
/// are released as soon as the method returns. LockOverlayViewModel scrubs its
/// in-memory reference immediately after a successful verify (T-06-05 best effort).</para>
/// </summary>
public sealed class MasterPasswordService : IMasterPasswordService
{
    // OWASP 2023 for PBKDF2-HMAC-SHA256. Test 10 (Stopwatch ≥100ms floor) enforces
    // the iteration count isn't silently dropped by a refactor — 600_000 on a typical
    // laptop takes 200-500ms, well above the 100ms floor.
    private const int Iterations = 600_000;

    // 256-bit salt, 256-bit derived key. SaltBytes=32 exceeds the 16-byte minimum in
    // NIST SP 800-132 §5.1. Larger than strictly necessary but cheap — salt is
    // per-password so rainbow-table resistance is the main concern.
    private const int SaltBytes = 32;
    private const int KeyBytes = 32;

    private const int CurrentSchemaVersion = 1;
    private static readonly HashAlgorithmName Alg = HashAlgorithmName.SHA256;
    private static readonly string VersionPrefix = $"v{CurrentSchemaVersion}";

    /// <summary>Wrong guesses allowed before waiting starts.</summary>
    internal const int FreeGuesses = 5;

    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(5);

    private readonly string _directory;
    private readonly string _filePath;
    private readonly TimeProvider _time;

    private int _wrongGuesses;
    private DateTimeOffset _nextGuessAt = DateTimeOffset.MinValue;

    /// <summary>Production ctor — resolves <c>%AppData%/Deskbridge/auth.json</c>.</summary>
    public MasterPasswordService()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Deskbridge"))
    {
    }

    /// <summary>
    /// Test / non-roaming ctor. <paramref name="directory"/> must be the DIRECTORY
    /// (e.g. a <c>TempDirScope</c> path); <c>auth.json</c> is appended automatically.
    /// </summary>
    public MasterPasswordService(string directory, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(directory);
        _time = time ?? TimeProvider.System;
        _directory = directory;
        _filePath = Path.Combine(_directory, "auth.json");
        try
        {
            Directory.CreateDirectory(_directory);
        }
        catch (Exception ex)
        {
            // Mirror AuditLogger's pattern — don't throw from the ctor. First
            // SetMasterPassword will surface the IO failure when it tries to write.
            Log.Error(ex, "MasterPasswordService could not pre-create directory {Directory}", _directory);
        }
    }

    /// <summary>
    /// Pure-algorithm helper. Exposed as <c>internal</c> so MasterPasswordServiceTests
    /// can drive the KDF without mutating <c>auth.json</c>. Not on <see cref="IMasterPasswordService"/>
    /// because production callers should always go through <see cref="SetMasterPassword"/> /
    /// <see cref="VerifyMasterPassword"/>.
    /// </summary>
    internal string HashNewPassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, Alg, KeyBytes);
        return $"{VersionPrefix}.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(key)}";
    }

    /// <summary>
    /// Pure-algorithm helper — verify <paramref name="password"/> against a raw
    /// envelope string. Used by both the production API and by unit tests that need
    /// to inject a known salt without round-tripping through disk.
    /// </summary>
    internal static bool Verify(string password, string stored)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (string.IsNullOrEmpty(stored)) return false;

        var parts = stored.Split('.');
        if (parts.Length != 3) return false;
        if (!string.Equals(parts[0], VersionPrefix, StringComparison.Ordinal)) return false;

        byte[] salt, expected;
        try
        {
            salt = Convert.FromBase64String(parts[1]);
            expected = Convert.FromBase64String(parts[2]);
        }
        catch (FormatException)
        {
            return false;
        }

        if (salt.Length != SaltBytes || expected.Length != KeyBytes) return false;

        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, Alg, KeyBytes);

        // T-06-03: FixedTimeEquals — non-constant-time compare leaks the derived
        // key byte-by-byte through the timing side channel.
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public bool IsMasterPasswordSet()
    {
        // The file being there is what counts. Treating an unreadable one as "no password yet"
        // would let anyone at the keyboard choose a new password by damaging it.
        return File.Exists(_filePath);
    }

    public bool IsPasswordFileDamaged()
    {
        if (!File.Exists(_filePath)) return false;
        try
        {
            var auth = ReadAuthFile();
            return auth is null
                || auth.SchemaVersion != CurrentSchemaVersion
                || !IsWellFormed(auth.PasswordHash);
        }
        catch (JsonException ex)
        {
            Log.Warning(ex, "auth.json is damaged");
            return true;
        }
        catch (Exception ex)
        {
            // Locked by a backup or virus scanner, most likely. Not damaged; try again later.
            Log.Warning(ex, "auth.json could not be read");
            return false;
        }
    }

    public TimeSpan RemainingWait
    {
        get
        {
            var left = _nextGuessAt - _time.GetUtcNow();
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    private static bool IsWellFormed(string? stored)
    {
        var parts = stored?.Split('.');
        if (parts is not { Length: 3 } || parts[0] != VersionPrefix) return false;
        Span<byte> buffer = stackalloc byte[SaltBytes + KeyBytes];
        return Convert.TryFromBase64String(parts[1], buffer, out var salt) && salt == SaltBytes
            && Convert.TryFromBase64String(parts[2], buffer, out var key) && key == KeyBytes;
    }

    public void SetMasterPassword(string password)
    {
        SetMasterPassword(password, "password");
    }

    public void SetMasterPassword(string password, string authMode)
    {
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(authMode);
        var hash = HashNewPassword(password);
        var auth = new AuthFile(hash, AuthMode: authMode, SchemaVersion: CurrentSchemaVersion);
        WriteAuthFileAtomically(auth);
    }

    public string GetAuthMode()
    {
        try
        {
            var auth = ReadAuthFile();
            return auth?.AuthMode ?? "password";
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read authMode from auth.json — defaulting to password");
            return "password";
        }
    }

    public void DeleteAuthFile()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                File.Delete(_filePath);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to delete auth.json at {Path}", _filePath);
        }
    }

    public bool VerifyMasterPassword(string password)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (RemainingWait > TimeSpan.Zero) return false;
        try
        {
            var auth = ReadAuthFile();
            if (auth is null) return false;
            if (auth.SchemaVersion != CurrentSchemaVersion)
            {
                Log.Warning("auth.json has unknown SchemaVersion={Version} - verify rejected", auth.SchemaVersion);
                return false;
            }
            var correct = Verify(password, auth.PasswordHash);
            CountGuess(correct);
            return correct;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "VerifyMasterPassword failed to read auth.json");
            return false;
        }
    }

    /// <summary>
    /// Five wrong guesses are free, then each further one doubles the wait: 5 s, 10 s, 20 s, up
    /// to 5 minutes. The count is kept in memory only, so restarting the app clears it; the lock
    /// keeps out people passing by, not somebody with access to the Windows account.
    /// </summary>
    internal void CountGuess(bool correct)
    {
        if (correct)
        {
            _wrongGuesses = 0;
            _nextGuessAt = DateTimeOffset.MinValue;
            return;
        }

        _wrongGuesses++;
        if (_wrongGuesses < FreeGuesses) return;
        var doublings = Math.Min(_wrongGuesses - FreeGuesses, 10);
        var wait = TimeSpan.FromSeconds(5 * Math.Pow(2, doublings));
        _nextGuessAt = _time.GetUtcNow() + (wait < LongestWait ? wait : LongestWait);
    }

    private AuthFile? ReadAuthFile()
    {
        if (!File.Exists(_filePath)) return null;
        var json = File.ReadAllText(_filePath, Encoding.UTF8);
        return JsonSerializer.Deserialize(json, AuthJsonContext.Default.AuthFile);
    }

    private void WriteAuthFileAtomically(AuthFile auth)
    {
        var json = JsonSerializer.Serialize(auth, AuthJsonContext.Default.AuthFile);
        var bomless = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var tmp = _filePath + ".tmp";

        // Same atomic tmp-rename pattern as JsonConnectionStore / WindowStateService:
        // a kill-9 between WriteAllText and Move leaves the destination untouched.
        File.WriteAllText(tmp, json, bomless);
        File.Move(tmp, _filePath, overwrite: true);
    }
}
