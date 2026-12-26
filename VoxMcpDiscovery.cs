using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;

namespace AutomaticChiselling;

public sealed class VoxMcpDiscoveryRecord
{
    public int Version { get; set; }
    public string Url { get; set; }
    public string Token { get; set; }
    public string SessionId { get; set; }
    public int Pid { get; set; }
    public string StartedUtc { get; set; }
}

/// <summary>Per-user discovery for the local MCP bridge. The bridge only reads; the server owns writes.</summary>
public static class VoxMcpDiscovery
{
    public const string HomeEnv = "AUTOCHISEL_MCP_HOME";
    const string PrivateSubdir = "private";
    const string FileName = "discovery.json";
    const string LockName = "discovery.lock";
    const int MaxFileBytes = 16 * 1024;
    const int LockTimeoutMs = 1500;

    static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static string Directory
    {
        get { return ResolveDirectory(); }
    }

    public static string FilePath
    {
        get { return Path.Combine(ResolveDirectory(), FileName); }
    }

    static string ResolveRoot()
    {
        string home = Environment.GetEnvironmentVariable(HomeEnv);
        if (!string.IsNullOrWhiteSpace(home)) return Path.GetFullPath(home);

        if (OperatingSystem.IsWindows())
        {
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local))
                local = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(local)) throw new InvalidOperationException("Per-user data directory is unavailable.");
            return Path.Combine(local, "AutoChisel", "mcp");
        }

        string runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtime)) return Path.Combine(runtime, "autochisel", "mcp");
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(profile)) throw new InvalidOperationException("Per-user data directory is unavailable.");
        return Path.Combine(profile, ".local", "state", "autochisel", "mcp");
    }

    static string ResolveDirectory()
    {
        return Path.Combine(ResolveRoot(), PrivateSubdir);
    }

    /// <summary>Writes a fresh discovery record atomically under the dedicated private subdirectory.</summary>
    public static void Write(VoxMcpDiscoveryRecord record)
    {
        if (record == null) throw new ArgumentNullException(nameof(record));
        string directory = ResolveDirectory();
        VoxMcpPrivateStorage.EnsurePrivateDirectory(directory);

        using (AcquireLock(directory))
        {
            string target = Path.Combine(directory, FileName);
            string temp = Path.Combine(directory, "discovery." + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
                {
                    stream.Write(json, 0, json.Length);
                    stream.Flush(flushToDisk: true);
                }
                VoxMcpPrivateStorage.ProtectFile(temp);
                var targetInfo = new FileInfo(target);
                if ((targetInfo.Exists && ((targetInfo.Attributes & FileAttributes.ReparsePoint) != 0 || targetInfo.LinkTarget != null)))
                    throw new IOException("Discovery file is a reparse point.");
                File.Move(temp, target, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
        }
    }

    /// <summary>Deletes discovery only when it still belongs to the given session. Never creates directories.</summary>
    public static bool DeleteIfOwned(string sessionId, string token)
    {
        if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(token)) return false;
        string directory;
        try { directory = ResolveDirectory(); }
        catch (InvalidOperationException) { return false; }
        if (!System.IO.Directory.Exists(directory)) return false;

        try
        {
            using (AcquireLock(directory))
            {
                if (!TryReadFile(directory, out VoxMcpDiscoveryRecord current, out _)) return false;
                if (!string.Equals(current.SessionId, sessionId, StringComparison.Ordinal)
                    || !string.Equals(current.Token, token, StringComparison.Ordinal))
                    return false;
                string target = Path.Combine(directory, FileName);
                if (!File.Exists(target)) return false;
                File.Delete(target);
                return true;
            }
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Reads and validates discovery without creating any directory or file.</summary>
    public static bool TryRead(out VoxMcpDiscoveryRecord record, out string error)
    {
        record = null;
        error = null;
        string directory;
        try { directory = ResolveDirectory(); }
        catch (InvalidOperationException)
        {
            error = "discovery_unavailable";
            return false;
        }

        if (!System.IO.Directory.Exists(directory))
        {
            error = "game_offline";
            return false;
        }
        try
        {
            VoxMcpPrivateStorage.RequirePrivateDirectory(directory);
        }
        catch (IOException)
        {
            error = "invalid_discovery";
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            error = "invalid_discovery";
            return false;
        }
        if (!TryReadFile(directory, out VoxMcpDiscoveryRecord parsed, out string readError))
        {
            error = readError;
            return false;
        }
        if (!Validate(parsed, out string validationError))
        {
            error = validationError;
            return false;
        }
        record = parsed;
        return true;
    }

    static bool TryReadFile(string directory, out VoxMcpDiscoveryRecord record, out string error)
    {
        record = null;
        error = null;
        string path = Path.Combine(directory, FileName);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { error = "game_offline"; return false; }
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null)
            {
                error = "invalid_discovery";
                return false;
            }
            VoxMcpPrivateStorage.RequirePrivateFile(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes)
            {
                error = "invalid_discovery";
                return false;
            }
            byte[] bytes;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan))
            {
                if (stream.Length <= 0 || stream.Length > MaxFileBytes)
                {
                    error = "invalid_discovery";
                    return false;
                }
                bytes = new byte[(int)stream.Length];
                int offset = 0;
                while (offset < bytes.Length)
                {
                    int read = stream.Read(bytes, offset, bytes.Length - offset);
                    if (read <= 0) break;
                    offset += read;
                }
                if (offset != bytes.Length)
                {
                    error = "invalid_discovery";
                    return false;
                }
            }
            record = JsonSerializer.Deserialize<VoxMcpDiscoveryRecord>(bytes, JsonOptions);
            if (record == null)
            {
                error = "invalid_discovery";
                return false;
            }
            return true;
        }
        catch (JsonException) { error = "invalid_discovery"; return false; }
        catch (IOException) { error = "invalid_discovery"; return false; }
        catch (UnauthorizedAccessException) { error = "invalid_discovery"; return false; }
        catch (NotSupportedException) { error = "invalid_discovery"; return false; }
    }

    static bool Validate(VoxMcpDiscoveryRecord record, out string error)
    {
        error = "invalid_discovery";
        if (record.Version != 1) return false;
        if (string.IsNullOrEmpty(record.SessionId) || record.SessionId.Length > 128) return false;
        for (int i = 0; i < record.SessionId.Length; i++)
        {
            char c = record.SessionId[i];
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                return false;
        }
        if (string.IsNullOrEmpty(record.Token) || record.Token.Length < 16 || record.Token.Length > 512) return false;
        for (int i = 0; i < record.Token.Length; i++)
        {
            char c = record.Token[i];
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
                return false;
        }
        if (string.IsNullOrEmpty(record.Url) || record.Url.Length > 2048) return false;
        if (!Uri.TryCreate(record.Url, UriKind.Absolute, out Uri uri)) return false;
        if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.IsLoopback) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)) return false;
        if (!string.Equals(uri.AbsolutePath, "/mcp", StringComparison.Ordinal)) return false;
        if (uri.Port <= 0 || uri.Port > 65535) return false;
        if (record.Pid <= 0) return false;
        error = null;
        return true;
    }

    static FileStream AcquireLock(string directory)
    {
        string lockPath = Path.Combine(directory, LockName);
        var lockInfo = new FileInfo(lockPath);
        if (lockInfo.Exists && ((lockInfo.Attributes & FileAttributes.ReparsePoint) != 0 || lockInfo.LinkTarget != null))
            throw new IOException("Discovery lock is a reparse point.");
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(LockTimeoutMs);
        while (true)
        {
            FileStream stream = null;
            try
            {
                stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
            }
            catch (IOException)
            {
                if (DateTime.UtcNow >= deadline) throw new IOException("Discovery file is busy.");
                Thread.Sleep(20);
                continue;
            }
            try
            {
                VoxMcpPrivateStorage.ProtectFile(lockPath);
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }
    }
}

/// <summary>Owner-only storage checks shared by discovery and bridge installation. Failures are never ignored.</summary>
internal static class VoxMcpPrivateStorage
{
    const UnixFileMode PrivateDirectoryMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    const UnixFileMode PrivateFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static void EnsurePrivateDirectory(string path)
    {
        Directory.CreateDirectory(path);
        EnsureDirectoryNotReparse(path);
        ProtectDirectory(path);
    }

    public static void EnsureDirectoryNotReparse(string path)
    {
        var info = new DirectoryInfo(path);
        if (!info.Exists) throw new DirectoryNotFoundException("Private directory does not exist.");
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null)
            throw new IOException("Private directory is a reparse point.");
    }

    public static void ProtectDirectory(string path)
    {
        EnsureDirectoryNotReparse(path);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, PrivateDirectoryMode);
            RequirePrivateDirectory(path);
            return;
        }

        SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
        if (user == null) throw new UnauthorizedAccessException("Current user SID is unavailable.");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
        RequirePrivateDirectory(path);
    }

    public static void ProtectFile(string path)
    {
        EnsureFileNotReparse(path);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, PrivateFileMode);
            RequirePrivateFile(path);
            return;
        }

        SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
        if (user == null) throw new UnauthorizedAccessException("Current user SID is unavailable.");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
        RequirePrivateFile(path);
    }

    public static void EnsureFileNotReparse(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("Private file does not exist.", path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.LinkTarget != null)
            throw new IOException("Private file is a reparse point.");
    }

    public static void RequirePrivateDirectory(string path)
    {
        EnsureDirectoryNotReparse(path);
        if (!OperatingSystem.IsWindows())
        {
            if (File.GetUnixFileMode(path) != PrivateDirectoryMode)
                throw new IOException("Private directory permissions are not owner-only.");
            return;
        }

        SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
        if (user == null) throw new UnauthorizedAccessException("Current user SID is unavailable.");
        DirectorySecurity security = new DirectoryInfo(path).GetAccessControl(AccessControlSections.Access);
        if (!security.AreAccessRulesProtected) throw new IOException("Private directory inherits access rules.");
        RequireOnlyUserRules(security.GetAccessRules(true, true, typeof(SecurityIdentifier)), user,
            "Private directory grants access to another identity.");
    }

    public static void RequirePrivateFile(string path)
    {
        EnsureFileNotReparse(path);
        if (!OperatingSystem.IsWindows())
        {
            if (File.GetUnixFileMode(path) != PrivateFileMode)
                throw new IOException("Private file permissions are not owner-only.");
            return;
        }

        SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
        if (user == null) throw new UnauthorizedAccessException("Current user SID is unavailable.");
        FileSecurity security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        if (!security.AreAccessRulesProtected) throw new IOException("Private file inherits access rules.");
        RequireOnlyUserRules(security.GetAccessRules(true, true, typeof(SecurityIdentifier)), user,
            "Private file grants access to another identity.");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static void RequireOnlyUserRules(AuthorizationRuleCollection rules, SecurityIdentifier user, string error)
    {
        if (rules == null || rules.Count == 0) throw new IOException(error);
        for (int i = 0; i < rules.Count; i++)
        {
            if (!(rules[i] is FileSystemAccessRule rule)
                || rule.AccessControlType != AccessControlType.Allow
                || !(rule.IdentityReference is SecurityIdentifier sid)
                || !sid.Equals(user)
                || (rule.FileSystemRights & FileSystemRights.FullControl) != FileSystemRights.FullControl)
                throw new IOException(error);
        }
    }
}
