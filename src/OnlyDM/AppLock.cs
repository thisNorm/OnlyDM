using System;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace OnlyDM;

internal enum AppPinCheck
{
    Match,
    Wrong,
    Wait,
    Unavailable,
}

internal sealed class AppLock
{
    private const int SaltSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 600_000;
    internal const int DefaultPinLength = 6;

    private readonly string _path;
    private byte[]? _verifier;
    private int _failedAttempts;
    private long _nextAttempt;

    internal AppLock(string path)
    {
        _path = path;
        try
        {
            var protectedValue = File.ReadAllText(path);
            IsConfigured = true;
            if (!LocalDataProtection.IsProtected(protectedValue)) return;

            var verifier = Convert.FromBase64String(LocalDataProtection.Unprotect(protectedValue));
            if (verifier.Length == SaltSize + KeySize)
                verifier = [DefaultPinLength, .. verifier];
            if (verifier.Length != 1 + SaltSize + KeySize || verifier[0] is not (4 or 6)) return;
            _verifier = verifier;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            IsConfigured = false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or Win32Exception)
        {
            // An unreadable credential must still require unlocking.
            IsConfigured = true;
        }
    }

    internal bool IsConfigured { get; private set; }

    internal int PinLength => _verifier?[0] ?? DefaultPinLength;

    internal static bool IsValidPin(string pin, int length) =>
        length is 4 or 6 && pin.Length == length && pin.All(character => character is >= '0' and <= '9');

    internal void Configure(string pin, int length)
    {
        if (IsConfigured || !IsValidPin(pin, length)) throw new InvalidOperationException();
        var verifier = new byte[1 + SaltSize + KeySize];
        verifier[0] = (byte)length;
        var salt = verifier.AsSpan(1, SaltSize);
        RandomNumberGenerator.Fill(salt);
        Rfc2898DeriveBytes.Pbkdf2(pin, salt, verifier.AsSpan(1 + SaltSize), Iterations, HashAlgorithmName.SHA256);

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = _path + ".tmp";
        File.WriteAllText(temporaryPath, LocalDataProtection.Protect(Convert.ToBase64String(verifier)));
        File.Move(temporaryPath, _path, overwrite: false);
        _verifier = verifier;
        IsConfigured = true;
    }

    internal AppPinCheck Check(string pin)
    {
        if (_verifier is null) return AppPinCheck.Unavailable;
        var now = Environment.TickCount64;
        if (now < _nextAttempt) return AppPinCheck.Wait;

        Span<byte> key = stackalloc byte[KeySize];
        var matches = false;
        if (IsValidPin(pin, PinLength))
        {
            Rfc2898DeriveBytes.Pbkdf2(pin, _verifier.AsSpan(1, SaltSize), key, Iterations, HashAlgorithmName.SHA256);
            matches = CryptographicOperations.FixedTimeEquals(key, _verifier.AsSpan(1 + SaltSize));
            CryptographicOperations.ZeroMemory(key);
        }
        if (matches)
        {
            _failedAttempts = 0;
            _nextAttempt = 0;
            return AppPinCheck.Match;
        }

        if (++_failedAttempts < 5) return AppPinCheck.Wrong;
        _failedAttempts = 0;
        _nextAttempt = Environment.TickCount64 + 30_000;
        return AppPinCheck.Wait;
    }

    internal AppPinCheck Disable(string pin)
    {
        var result = Check(pin);
        if (result != AppPinCheck.Match) return result;
        File.Delete(_path);
        if (_verifier is not null) CryptographicOperations.ZeroMemory(_verifier);
        _verifier = null;
        IsConfigured = false;
        return result;
    }
}
