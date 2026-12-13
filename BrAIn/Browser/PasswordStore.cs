using System.Security.Cryptography;
using System.Text.Json;

namespace BrAIn.Browser;

/// <summary>
/// The credential vault. Entries live in <c>passwords.dat</c> under the profile
/// store directory, AES-256-GCM encrypted with a random 256-bit key. The key is
/// protected by the OS credential store — macOS Keychain (generic-password item),
/// Windows DPAPI or the Linux Secret Service (see <c>PasswordStore.Linux.cs</c>) — and held in memory for the
/// process lifetime so the OS prompt (if any) happens once per launch, not per lookup. If key protection
/// is unavailable the key falls back to a permission-locked file; the store
/// still encrypts, just without OS binding.
///
/// The rules that keep a vault from being lost:
///   · nothing is written over passwords.dat unless it was decrypted first (or there was none) — a locked or refused
///     keychain/keyring leaves the file untouched, and changes made meanwhile are kept in memory and replayed onto the
///     real vault as soon as its key is available (<see cref="LastProblem"/> tells the UI they are not on disk yet);
///   · a vault whose key is certainly gone (no keystore item, no key file, or only keys that don't open it) is moved
///     aside as <c>passwords.dat.unreadable-&lt;time&gt;</c> — never deleted — and only when the user saves something new;
///   · every change re-reads the file first, under a cross-process lock, so two BrAIn processes on one profile merge
///     instead of the last writer erasing the other's logins;
///   · an existing keystore item is never overwritten (macOS used to replace the one shared Keychain item, which made
///     every other profile's vault undecryptable).
/// </summary>
internal sealed partial class PasswordStore
{
    /// <summary>One saved login. Origin is scheme://host[:port] — the browser
    /// never stores credentials for a host the tab wasn't actually on.</summary>
    internal sealed record Entry(string Id, string Origin, string User, string Pass, long Created, long Used);

    public enum UpsertResult { Same, Updated, Added }

    /// <summary>What getting the vault key came to. Lost = the key that sealed the vault on disk is certainly not coming
    /// back; Unavailable = it may (keychain locked, prompt refused, no keyring this session, an unexpected error).</summary>
    private enum KeyOutcome { Ok, Unavailable, Lost }

    private enum DiskState { Unknown, Loaded, Unavailable }

    private readonly string _path;
    private readonly string _keyPath;
    private readonly string _lockPath;
    private readonly object _gate = new();
    private List<Entry> _items = new();
    private DiskState _disk = DiskState.Unknown;
    private (DateTime Time, long Length) _stamp = (DateTime.MinValue, -1);
    /// <summary>Changes not on disk yet (made while the vault couldn't be opened, or a write failed). Replayed onto the
    /// file's contents whenever it is (re)read, dropped once a save succeeds.</summary>
    private readonly List<Action<List<Entry>>> _pending = new();
    private byte[]? _key;

    /// <summary>Why the last change is only in memory, in words for the user; null when it reached the disk.</summary>
    public string? LastProblem { get; private set; }

    public PasswordStore(string storeDir)
    {
        _path = Path.Combine(storeDir, "passwords.dat");
        _keyPath = Path.Combine(storeDir, "pwkey.bin");
        _lockPath = Path.Combine(storeDir, "passwords.lock");
    }

    // ---------------- key management ----------------

    /// <summary>The key that opens the vault on disk, or — when there is no vault yet — a key for a new one (created and
    /// protected on first use). Null with the reason in <paramref name="outcome"/> when neither is possible.</summary>
    private byte[]? Key(out KeyOutcome outcome)
    {
        outcome = KeyOutcome.Ok;
        if (_key is not null) return _key;
        var k = OperatingSystem.IsLinux() ? LinuxKey(out outcome) : OsKey(out outcome);
        if (k is not null) { _key = k; outcome = KeyOutcome.Ok; }
        return k;
    }

    /// <summary>macOS (Keychain, then the fallback key file) and Windows (DPAPI-protected key file).</summary>
    private byte[]? OsKey(out KeyOutcome outcome)
    {
        outcome = KeyOutcome.Ok;
        var candidates = new List<byte[]>();
        var storeUnavailable = false;   // the OS keystore may still hold the key: don't call it lost
        byte[]? keychainKey = null;
        var keychainMissing = false;
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var k = Mac.WkKeychain.Read(out var st);
                if (st == Mac.WkKeychain.ReadStatus.Found && k is { Length: 32 }) { keychainKey = k; candidates.Add(k); }
                else if (st == Mac.WkKeychain.ReadStatus.NotFound) keychainMissing = true;
                else storeUnavailable = true;
            }
            if (File.Exists(_keyPath))
            {
                var raw = File.ReadAllBytes(_keyPath);
                var fk = OperatingSystem.IsWindows() ? Native.Win32.DpapiUnprotect(raw) : raw;
                if (fk is { Length: 32 }) candidates.Add(fk);
                else if (OperatingSystem.IsWindows()) storeUnavailable = true; // DPAPI refused: may work in a later session
            }
        }
        catch { storeUnavailable = true; }

        if (VaultShape() == Shape.Sealed)
        {
            foreach (var c in candidates)
                if (Opens(c)) return c;
            outcome = storeUnavailable ? KeyOutcome.Unavailable : KeyOutcome.Lost;
            Console.Error.WriteLine("[passwords] no key opens the saved vault (" +
                (storeUnavailable ? "the keychain/key store refused or is locked" : candidates.Count == 0 ? "its key is gone" : "the stored key belongs to another vault") +
                "); it is left untouched");
            return null;
        }

        // No vault on disk: any key we can keep will do.
        if (keychainKey is not null) return keychainKey;
        if (OperatingSystem.IsWindows() && candidates.Count > 0) return candidates[0];
        if (OperatingSystem.IsMacOS() && candidates.Count > 0) return candidates[0]; // earlier fallback-mode key file

        var fresh = RandomNumberGenerator.GetBytes(32);
        try
        {
            // Add-only: an item that exists but could not be read is never replaced (see WkKeychain.Write).
            if (OperatingSystem.IsMacOS() && keychainMissing && Mac.WkKeychain.Write(fresh)) return fresh;
            if (OperatingSystem.IsWindows())
            {
                var blob = Native.Win32.DpapiProtect(fresh);
                if (blob is not null) { KeepAsideIfPresent(_keyPath); WriteSecretFile(_keyPath, blob); return fresh; }
            }
            // Last resort: the key file is still encryption-at-rest, just not bound to the OS account. Owner-only.
            KeepAsideIfPresent(_keyPath);
            WriteSecretFile(_keyPath, fresh);
            return fresh;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[passwords] could not store a vault key: " + ex.Message);
            outcome = KeyOutcome.Unavailable;
            return null;
        }
    }

    // ---------------- the vault file ----------------

    private enum Shape { None, Sealed, Damaged }

    /// <summary>Sealed = passwords.dat exists and has the shape of a vault (only its key opens it); Damaged = it exists
    /// but is not one (truncated, not our JSON); None = there is no file.</summary>
    private Shape VaultShape()
    {
        try
        {
            if (!File.Exists(_path)) return Shape.None;
            return TryReadVault(out _, out _) ? Shape.Sealed : Shape.Damaged;
        }
        catch { return Shape.Damaged; }
    }

    private bool TryReadVault(out byte[] nonce, out byte[] data)
    {
        nonce = data = Array.Empty<byte>();
        try
        {
            using var parsed = JsonDocument.Parse(File.ReadAllText(_path));
            var doc = parsed.RootElement;
            nonce = Convert.FromBase64String(doc.GetProperty("n").GetString()!);
            data = Convert.FromBase64String(doc.GetProperty("d").GetString()!);
            return nonce.Length == 12 && data.Length >= 16;
        }
        catch { return false; }
    }

    /// <summary>True when AES-GCM authenticates the vault under this key (the plaintext is discarded at once).</summary>
    private bool Opens(byte[] key) => Decrypt(key) is { } plain && Zero(plain);

    private static bool Zero(byte[] b) { CryptographicOperations.ZeroMemory(b); return true; }

    private byte[]? Decrypt(byte[] key)
    {
        if (!TryReadVault(out var nonce, out var data)) return null;
        var plain = new byte[data.Length - 16];
        try
        {
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(nonce, data[..^16], data[^16..], plain);
            return plain;
        }
        catch { CryptographicOperations.ZeroMemory(plain); return null; }
    }

    private (DateTime, long) Stamp()
    {
        try
        {
            var fi = new FileInfo(_path);
            return fi.Exists ? (fi.LastWriteTimeUtc, fi.Length) : (DateTime.MinValue, -1);
        }
        catch { return (DateTime.MinValue, -1); }
    }

    /// <summary>Moves a file aside as <c>name.unreadable-&lt;time&gt;</c> (copying a key file, so a later recovery has both).</summary>
    private static void KeepAsideIfPresent(string path, bool move = false)
    {
        try
        {
            if (!File.Exists(path)) return;
            var aside = path + ".unreadable-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (move) File.Move(path, aside, overwrite: true);
            else File.Copy(path, aside, overwrite: true);
        }
        catch { }
    }

    /// <summary>Owner-only (0600) on macOS/Linux from the moment it exists, flushed, then renamed in.</summary>
    private static void WriteSecretFile(string path, byte[] bytes)
    {
        var tmp = path + "." + Environment.ProcessId + ".tmp";
        try { File.Delete(tmp); } catch { }
        var opts = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var fs = new FileStream(tmp, opts))
        {
            fs.Write(bytes);
            fs.Flush(true);
        }
        File.Move(tmp, path, overwrite: true);
    }

    // ---------------- loading ----------------

    /// <summary>Brings <see cref="_items"/> up to date with the disk. Reads never retry a key that failed (a refused
    /// keychain prompt must not come back on every login page); changes do (<paramref name="retry"/>), and only a change
    /// may set aside a vault whose key is gone (<paramref name="mutating"/>).</summary>
    private void EnsureLoaded(bool retry = false, bool mutating = false)
    {
        // Another BrAIn process on this profile saved since we read or wrote the file: read it again.
        if (_disk == DiskState.Loaded && Stamp() != _stamp) _disk = DiskState.Unknown;
        if (_disk == DiskState.Loaded) return;
        if (_disk == DiskState.Unavailable && !retry) return;
        Load(mutating);
    }

    private void Load(bool mutating)
    {
        var shape = VaultShape();
        if (shape == Shape.Damaged)
        {
            if (!mutating) { Unavailable("the saved vault file is damaged"); return; }
            Console.Error.WriteLine("[passwords] passwords.dat is not a readable vault; kept aside as passwords.dat.unreadable-*");
            KeepAsideIfPresent(_path, move: true);
            shape = Shape.None;
        }

        var items = new List<Entry>();
        if (shape == Shape.Sealed)
        {
            byte[]? plain = null;
            if (_key is not null) plain = Decrypt(_key);
            if (plain is null)
            {
                _key = null; // another process may have started a new vault under a new key
                var key = Key(out var outcome);
                plain = key is null ? null : Decrypt(key);
                if (plain is null)
                {
                    if (outcome == KeyOutcome.Lost && mutating)
                    {
                        // The key is certainly gone: keep the old file (and any key file) for a recovery, start a new vault.
                        Console.Error.WriteLine("[passwords] the saved vault can't be opened with any key BrAIn has; kept aside as passwords.dat.unreadable-*, starting a new one");
                        KeepAsideIfPresent(_keyPath);
                        KeepAsideIfPresent(_path, move: true);
                        _key = null;
                    }
                    else
                    {
                        Unavailable(outcome == KeyOutcome.Lost
                            ? "the saved passwords can't be opened (their key is gone); saving a new one keeps the old file aside"
                            : KeyUnavailableText());
                        return;
                    }
                }
            }
            if (plain is not null)
            {
                try
                {
                    using var doc = JsonDocument.Parse(plain);
                    foreach (var el in doc.RootElement.EnumerateArray())
                        items.Add(new Entry(
                            el.GetProperty("i").GetString() ?? "",
                            el.GetProperty("o").GetString() ?? "",
                            el.GetProperty("u").GetString() ?? "",
                            el.GetProperty("p").GetString() ?? "",
                            el.TryGetProperty("c", out var c) ? c.GetInt64() : 0,
                            el.TryGetProperty("m", out var m) ? m.GetInt64() : 0));
                }
                finally { CryptographicOperations.ZeroMemory(plain); }
            }
        }
        foreach (var change in _pending) change(items);
        _items = items;
        _stamp = Stamp();
        _disk = DiskState.Loaded;
    }

    /// <summary>The vault on disk can't be read right now: keep the session's own changes visible, touch nothing on disk.</summary>
    private void Unavailable(string why)
    {
        if (_disk != DiskState.Unavailable)
        {
            var items = new List<Entry>();
            foreach (var change in _pending) change(items);
            _items = items;
        }
        _disk = DiskState.Unavailable;
        LastProblem = why;
    }

    private string KeyUnavailableText() => OperatingSystem.IsMacOS()
        ? "BrAIn could not read its key from the Keychain (locked, or access was refused)"
        : OperatingSystem.IsLinux()
            ? "BrAIn could not read its key from the keyring (locked, or no keyring this session)"
            : "Windows could not unlock BrAIn's key for this user";

    // ---------------- persistence ----------------

    /// <summary>Applies a change to the latest vault and writes it. Holds a cross-process lock from re-reading the file to
    /// renaming the new one in, so a second BrAIn on the same profile can't interleave and erase this change.</summary>
    private T Mutate<T>(Func<List<Entry>, T> change)
    {
        lock (_gate)
        {
            using var processLock = ProcessLock();
            EnsureLoaded(retry: true, mutating: true);
            var result = change(_items);
            _pending.Add(list => change(list));
            if (_disk == DiskState.Loaded && Save())
            {
                _pending.Clear();
                LastProblem = null;
            }
            return result;
        }
    }

    private FileStream? ProcessLock()
    {
        for (var i = 0; i < 60; i++)
        {
            try { return new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) { Thread.Sleep(50); } // the other process holds it for a few milliseconds
            catch { return null; }                    // can't lock here (read-only folder ...): go on unlocked
        }
        return null;
    }

    private bool Save()
    {
        try
        {
            var key = Key(out var outcome);
            if (key is null)
            {
                LastProblem = outcome == KeyOutcome.Unavailable ? KeyUnavailableText() : "BrAIn could not store a key for the vault";
                return false;
            }
            var plain = JsonSerializer.SerializeToUtf8Bytes(
                _items.Select(e => new { i = e.Id, o = e.Origin, u = e.User, p = e.Pass, c = e.Created, m = e.Used }));
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ct = new byte[plain.Length];
            var tag = new byte[16];
            using (var gcm = new AesGcm(key, 16))
                gcm.Encrypt(nonce, plain, ct, tag);
            CryptographicOperations.ZeroMemory(plain);
            var json = JsonSerializer.Serialize(new
            {
                v = 1,
                n = Convert.ToBase64String(nonce),
                d = Convert.ToBase64String(ct.Concat(tag).ToArray()),
            });
            // Write-then-rename so a crash mid-save can't leave a half file; owner-only on macOS/Linux.
            WriteSecretFile(_path, System.Text.Encoding.UTF8.GetBytes(json));
            _stamp = Stamp();
            return true;
        }
        catch (Exception ex)
        {
            LastProblem = "the vault file could not be written (" + ex.Message + ")";
            return false;
        }
    }

    // ---------------- queries ----------------

    /// <summary>Origin match is exact — scheme+host+port — so a cred saved on
    /// https://site never fills on http://site or a subdomain lookalike.</summary>
    public IReadOnlyList<Entry> ListFor(string origin)
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _items.Where(e => e.Origin == origin).ToArray();
        }
    }

    /// <summary>Every entry, for the about:passwords manager page.</summary>
    public IReadOnlyList<Entry> All()
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _items.OrderByDescending(e => e.Used).ToArray();
        }
    }

    /// <summary>Add or update. Same user+pass at the origin = no-op (Used
    /// bumps so recently-used sorts first); same user new pass = update in
    /// place so the manager never shows duplicate rows.</summary>
    public UpsertResult Upsert(string origin, string user, string pass)
    {
        if (string.IsNullOrEmpty(pass)) return UpsertResult.Same;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var newId = Guid.NewGuid().ToString("N")[..12];
        return Mutate(items =>
        {
            var i = items.FindIndex(e => e.Origin == origin && e.User == user);
            if (i >= 0 && items[i].Pass == pass)
            {
                items[i] = items[i] with { Used = now };
                return UpsertResult.Same;
            }
            if (i >= 0) items[i] = items[i] with { Pass = pass, Used = now };
            else items.Add(new Entry(newId, origin, user, pass, now, now));
            return i >= 0 ? UpsertResult.Updated : UpsertResult.Added;
        });
    }

    /// <summary>Logins imported from another browser, in one write. A login BrAIn already has for the same site and user
    /// name is left as it is (the import used to overwrite newer passwords, and re-encrypted the vault once per entry).
    /// Returns how many were added.</summary>
    public int ImportMany(IEnumerable<(string Origin, string User, string Pass)> logins)
    {
        var rows = logins.Where(l => !string.IsNullOrEmpty(l.Pass))
            .Select(l => (l.Origin, l.User, l.Pass, Id: Guid.NewGuid().ToString("N")[..12])).ToList();
        if (rows.Count == 0) return 0;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Mutate(items =>
        {
            var added = 0;
            foreach (var r in rows)
            {
                if (items.Any(e => e.Origin == r.Origin && e.User == r.User)) continue;
                items.Add(new Entry(r.Id, r.Origin, r.User, r.Pass, now, 0));
                added++;
            }
            return added;
        });
    }

    /// <summary>Does the store already hold this exact user+pass? Used to
    /// suppress the save prompt when the vault already has the login.</summary>
    public bool HasExact(string origin, string user, string pass)
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _items.Any(e => e.Origin == origin && e.User == user && e.Pass == pass);
        }
    }

    /// <summary>Any credential at all for the origin — even a different
    /// username still means "this site is handled", so an update prompt is
    /// appropriate rather than silence.</summary>
    public bool HasAny(string origin)
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _items.Any(e => e.Origin == origin);
        }
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (!_items.Any(e => e.Id == id)) return false;
        }
        return Mutate(items =>
        {
            var i = items.FindIndex(e => e.Id == id);
            if (i < 0) return false;
            items.RemoveAt(i);
            return true;
        });
    }
}
