using System.Globalization;
using Resesh.Core.Models;
using Resesh.Core.Storage;

namespace Resesh.Core.Import;

internal readonly record struct SecureCrtConfigSettings(
    string? ConfigPath,
    bool StorePersonalDataSeparately,
    string? PersonalDataPath);

internal interface ISecureCrtConfigSource
{
    SecureCrtConfigSettings GetSettings();
}

internal sealed class WindowsSecureCrtConfigSource : ISecureCrtConfigSource
{
    private const string SecureCrtKeyPath = @"Software\VanDyke\SecureCRT";
    private const string ConfigPathValueName = "Config Path";
    private const string StorePersonalDataSeparatelyValueName = "Store Personal Data Separately";
    private const string PersonalDataPathValueName = "Personal Data Path";

    public SecureCrtConfigSettings GetSettings()
    {
        if (!OperatingSystem.IsWindows())
            return default;

        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(SecureCrtKeyPath);
            return new SecureCrtConfigSettings(
                key?.GetValue(ConfigPathValueName) as string,
                key?.GetValue(StorePersonalDataSeparatelyValueName) is int and not 0,
                key?.GetValue(PersonalDataPathValueName) as string);
        }
        catch (Exception)
        {
            return default;
        }
    }
}

/// <summary>
/// Reads SecureCRT's Config\Sessions directory and overlays usernames from the matching
/// personal-data session files when separate personal storage is enabled. The directory
/// structure is the folder tree. Passwords stay encrypted and are intentionally not imported;
/// password sessions are marked "credential needed"; key sessions use shared key references.
/// </summary>
public static class SecureCrtImporter
{
    private static readonly string[] SkippedFileNames = ["__FolderData__.ini", "Default.ini"];

    public static ImportScanResult ScanDefault() => ScanDefault(new WindowsSecureCrtConfigSource());

    internal static ImportScanResult ScanDefault(ISecureCrtConfigSource source)
    {
        var (configSessionsPath, personalSessionsPath) = GetSessionPaths(source);
        return Directory.Exists(configSessionsPath)
            ? Scan(configSessionsPath, personalSessionsPath)
            : new ImportScanResult { Importable = [], Skipped = [] };
    }

    internal static (string ConfigSessionsPath, string? PersonalSessionsPath) GetSessionPaths(
        ISecureCrtConfigSource source)
    {
        var settings = source.GetSettings();
        var configPath = string.IsNullOrWhiteSpace(settings.ConfigPath)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "VanDyke",
                "Config")
            : settings.ConfigPath.Trim();
        var personalSessionsPath =
            settings.StorePersonalDataSeparately && !string.IsNullOrWhiteSpace(settings.PersonalDataPath)
                ? Path.Combine(settings.PersonalDataPath.Trim(), "Sessions")
                : null;
        return (Path.Combine(configPath, "Sessions"), personalSessionsPath);
    }

    public static ImportScanResult Scan(string sessionsDir) => Scan(sessionsDir, personalSessionsDir: null);

    private static ImportScanResult Scan(string sessionsDir, string? personalSessionsDir)
    {
        var importable = new List<ImportCandidate>();
        var skipped = new List<ImportCandidate>();

        foreach (var file in Directory.EnumerateFiles(sessionsDir, "*.ini", SearchOption.AllDirectories))
        {
            var fileName = Path.GetFileName(file);
            if (SkippedFileNames.Contains(fileName, StringComparer.OrdinalIgnoreCase))
                continue;

            var relative = Path.GetRelativePath(sessionsDir, file);
            var folder = FolderPaths.Normalize(Path.GetDirectoryName(relative) ?? "");
            var content = File.ReadAllText(file);
            var candidate = Parse(content, Path.GetFileNameWithoutExtension(fileName), folder, relative);
            if (personalSessionsDir is not null)
            {
                var personalFile = Path.Combine(personalSessionsDir, relative);
                if (File.Exists(personalFile))
                {
                    var personalContent = File.ReadAllText(personalFile);
                    content += "\n" + personalContent;
                    candidate = candidate with
                    {
                        Username = GetStringValue(personalContent, "Username")?.Trim() ?? candidate.Username,
                        PasswordFingerprint = PasswordFingerprint(GetStringValue(content, "Password V2")),
                        PrivateKeyPath = GetIdentity(personalContent) ?? candidate.PrivateKeyPath,
                    };
                }
            }
            var configRoot = Path.GetFullPath(Path.Combine(sessionsDir, ".."));
            var personalRoot = personalSessionsDir is null ? configRoot
                : Path.GetFullPath(Path.Combine(personalSessionsDir, ".."));
            if (candidate.Protocol is ImportCandidate.TelnetProtocol or ImportCandidate.SerialProtocol
                || !OffersPublicKey(content))
                candidate = candidate with { PrivateKeyPath = null };
            else if (UsesGlobalKey(content))
                candidate = candidate with { PrivateKeyPath = GlobalIdentity(configRoot, personalRoot) };
            if (candidate.PrivateKeyPath is { } identity)
            {
                identity = identity.Replace("${VDS_CONFIG_PATH}", configRoot)
                    .Replace("${VDS_USER_DATA_PATH}", personalRoot);
                candidate = candidate with { PrivateKeyPath = PrivateKeyFor(ImportKeyPath.Resolve(identity, configRoot)) };
            }
            (candidate.IsSupported ? importable : skipped).Add(candidate);
        }

        return new ImportScanResult
        {
            Importable = importable.OrderBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase).ToList(),
            Skipped = skipped.OrderBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase).ToList(),
        };
    }

    /// <summary>
    /// Parses one .ini. Lines look like S:"Hostname"=10.0.0.1 and D:"[SSH2] Port"=00000016
    /// (D: values are 8-digit hex). Unknown keys are ignored. A session file keeps settings
    /// for every protocol it was ever switched to, so the port is read from the key of its
    /// current protocol ("[SSH2] Port", "[SSH1] Port", or plain "Port" for telnet), never
    /// just the first port key in the file; a missing port falls back to the protocol default.
    /// </summary>
    private const int RdpPort = 3389;

    public static ImportCandidate Parse(string iniContent, string name, string folderPath, string relativePath)
    {
        string host = "", username = "", protocol = "", description = "";
        string? serialPort = null, pipeName = null;
        int? baudRate = null, dataBits = null, parity = null, stopBits = null;
        var ctsFlow = false;
        var rtsFlow = 0;
        var xonFlow = false;
        var dsrFlow = false;
        var dtrFlow = 0;
        var hasMultilineDescription = false;
        var ports = new Dictionary<string, int>();
        var lines = iniContent.Split('\n');

        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var line = lines[lineIndex].TrimEnd('\r').Trim();
            if (!TryParseLine(line, out var kind, out var key, out var value))
                continue;

            if (kind == 'S')
            {
                switch (key)
                {
                    case "Hostname": host = value; break;
                    case "Username": username = value; break;
                    case "Protocol Name": protocol = value.Trim().ToUpperInvariant(); break;
                    case "Description" when !hasMultilineDescription: description = value.Trim(); break;
                    case "Com Port": serialPort = value.Trim(); break;
                    case "Name Of Pipe": pipeName = value.Trim(); break;
                }
            }
            else if (kind == 'Z' && key == "Description")
            {
                // Real session files store nonempty descriptions as Z:"Description"=<count>
                // followed by that many indented lines; 00000000 means no description.
                // The count is untrusted: grow only as lines are actually consumed.
                var count = TryParseDHex(value, out var parsedCount) ? Math.Max(0, parsedCount) : 0;
                var parts = new List<string>();
                for (var part = 0; part < count && lineIndex + 1 < lines.Length; part++)
                    parts.Add(lines[++lineIndex].TrimEnd('\r').Trim());
                description = string.Join('\n', parts);
                hasMultilineDescription = true;
            }
            else if (kind == 'D')
            {
                var number = TryParseDHex(value, out var parsed) ? parsed : (int?)null;
                if (number is null)
                    continue;
                switch (key)
                {
                    case "[SSH2] Port" or "[SSH1] Port" or "Port" when number is > 0 and <= 65535:
                        ports.TryAdd(key, number.Value);
                        break;
                    case "Baud Rate": baudRate = number; break;
                    case "Data Bits": dataBits = number; break;
                    case "Parity": parity = number; break;
                    case "Stop Bits": stopBits = number; break;
                    case "CTS Flow": ctsFlow = number != 0; break;
                    case "RTS Flow Control": rtsFlow = number ?? 0; break;
                    case "XON Flow": xonFlow = number != 0; break;
                    case "DSR Flow": dsrFlow = number != 0; break;
                    case "DTR Flow Control": dtrFlow = number ?? 0; break;
                }
            }
        }

        // An RDP session can keep a stale "SSH2" protocol name; its current-protocol port
        // (the plain key) then still says 3389. SSH sessions store theirs under "[SSH2] Port".
        if (protocol is "SSH2" or "SSH1" && ports.GetValueOrDefault("Port") == RdpPort
            && iniContent.Contains("\"RDP ", StringComparison.Ordinal))
        {
            protocol = "RDP";
        }

        // SSH sessions fall back to the plain key, which older SecureCRT versions wrote.
        var port = protocol switch
        {
            "SSH2" => ports.GetValueOrDefault("[SSH2] Port", ports.GetValueOrDefault("Port")),
            "SSH1" => ports.GetValueOrDefault("[SSH1] Port", ports.GetValueOrDefault("Port")),
            _ => ports.GetValueOrDefault("Port"),
        };

        var serial = protocol == ImportCandidate.SerialProtocol
            ? ParseSerial(serialPort ?? pipeName, serialPort is not null, baudRate, dataBits, parity, stopBits,
                ctsFlow, rtsFlow, xonFlow, dsrFlow, dtrFlow)
            : null;
        if (serial is not null)
        {
            // SecureCRT lets RTS/CTS, DTR/DSR and XON/XOFF be enabled together; resesh's
            // single flow-control mode keeps one in a fixed precedence. Tell the user what
            // was dropped rather than silently narrowing the session.
            var dropped = new List<string>();
            var rts = ctsFlow || rtsFlow == 2;
            var dtr = dsrFlow || dtrFlow == 2;
            if (rts)
            {
                if (dtr) dropped.Add("DTR/DSR");
                if (xonFlow) dropped.Add("XON/XOFF");
            }
            else if (dtr && xonFlow)
            {
                dropped.Add("XON/XOFF");
            }
            if (dropped.Count > 0)
            {
                var kept = serial.FlowControl switch
                {
                    SerialFlowControl.RtsCts => "RTS/CTS",
                    SerialFlowControl.DtrDsr => "DTR/DSR",
                    SerialFlowControl.XonXoff => "XON/XOFF",
                    _ => "none",
                };
                var note = $"Flow control: kept {kept}; not imported: {string.Join(", ", dropped)}.";
                description = string.IsNullOrEmpty(description) ? note : description + "\n" + note;
            }
        }

        return new ImportCandidate
        {
            Name = name,
            FolderPath = folderPath,
            RelativePath = relativePath,
            Host = serial is not null ? "" : host.Trim(),
            Port = port > 0 ? port : ImportCandidate.DefaultPort(protocol),
            Username = protocol is ImportCandidate.TelnetProtocol or ImportCandidate.SerialProtocol ? "" : username.Trim(),
            Protocol = protocol,
            PrivateKeyPath = protocol is ImportCandidate.TelnetProtocol or ImportCandidate.SerialProtocol
                ? null : GetIdentity(iniContent),
            PasswordFingerprint = protocol is ImportCandidate.TelnetProtocol or ImportCandidate.SerialProtocol
                ? null : PasswordFingerprint(GetStringValue(iniContent, "Password V2")),
            Serial = serial,
            Notes = description,
        };
    }

    /// <summary>SecureCRT stores serial line settings as D: hex numbers. Simple values are
    /// referenced directly; invalid or out-of-range values fall back to the documented defaults
    /// for the protocol rather than making the whole session unusable.</summary>
    private static SerialTarget? ParseSerial(string? port, bool isComPort, int? baudRate, int? dataBits,
        int? parity, int? stopBits, bool ctsFlow, int rtsFlow, bool xonFlow, bool dsrFlow, int dtrFlow)
    {
        if (!isComPort)
            return null;
        var portName = SerialTarget.NormalizePortName(port);
        if (portName is null)
            return null;
        var speed = baudRate is >= SerialTarget.MinBaudRate and <= SerialTarget.MaxBaudRate ? baudRate.Value : 38400;
        var bits = dataBits is >= 5 and <= 8 ? dataBits.Value : 8;
        var stop = stopBits switch
        {
            1 => SerialStopBits.OnePointFive,
            2 => SerialStopBits.Two,
            _ => SerialStopBits.One,
        };
        var flow = ctsFlow || rtsFlow == 2
            ? SerialFlowControl.RtsCts
            : dsrFlow || dtrFlow == 2 ? SerialFlowControl.DtrDsr
            : xonFlow ? SerialFlowControl.XonXoff : SerialFlowControl.None;
        return new SerialTarget
        {
            PortName = portName,
            BaudRate = speed,
            DataBits = bits,
            Parity = parity switch
            {
                1 => SerialParity.Odd,
                2 => SerialParity.Even,
                3 => SerialParity.Mark,
                4 => SerialParity.Space,
                _ => SerialParity.None,
            },
            StopBits = stop,
            FlowControl = flow,
        };
    }

    private static bool TryParseDHex(string value, out int result) =>
        int.TryParse(value.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out result);

    /// <summary>
    /// Lets sessions be grouped by saved password without decrypting anything. SecureCRT's
    /// "Password V2" is AES-CBC over [length][password][SHA-256 of it][random padding].
    /// "03:" prepends a salt used to derive its key and IV; "02:" derives its key from the
    /// config passphrase. Padding occupies 8–23 bytes, so omit the final two cipher blocks.
    /// All remaining blocks are deterministic and include the entire password plus at least
    /// eight checksum bytes. Comparing only two leading blocks would conflate long passwords
    /// of the same length and prefix. The token never contains ciphertext or plaintext.
    /// </summary>
    internal static string? PasswordFingerprint(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
            return null;
        stored = stored.Trim();
        var saltHex = stored.StartsWith("03:", StringComparison.Ordinal) ? 16 * 2
            : stored.StartsWith("02:", StringComparison.Ordinal) ? 0
            : -1;
        var ciphertextHex = stored.Length - 3 - saltHex;
        if (saltHex < 0 || ciphertextHex < 3 * 16 * 2 || ciphertextHex % (16 * 2) != 0
            || stored.AsSpan(3).ContainsAnyExcept("0123456789abcdefABCDEF"))
            return null;
        var deterministicHex = stored.Length - 2 * 16 * 2;
        var leading = System.Text.Encoding.ASCII.GetBytes(stored[..deterministicHex].ToLowerInvariant());
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(leading));
    }

    private static string? GetIdentity(string content) =>
        GetStringValue(content, "Identity Filename V2")
        ?? GetStringValue(content, "Identity Filename")
        ?? GetStringValue(content, "SSH1 Identity Filename V2");

    /// <summary>
    /// The key behind "Use global public key". SecureCRT keeps it in SSH2.ini (Global
    /// Options › SSH2); older versions kept it in Global.ini. Personal data overrides config.
    /// </summary>
    private static string? GlobalIdentity(string configRoot, string personalRoot)
    {
        foreach (var root in new[] { personalRoot, configRoot }.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var file in new[] { "SSH2.ini", "Global.ini" })
            {
                var path = Path.Combine(root, file);
                if (File.Exists(path) && GetIdentity(File.ReadAllText(path)) is { Length: > 0 } identity)
                    return identity;
            }
        }
        return null;
    }

    private static readonly string[] PrivateKeyExtensions = ["", ".key", ".pem", ".ppk"];

    /// <summary>SecureCRT records the public key file (*.pub); the private key sits beside it,
    /// with no extension or as .key/.pem/.ppk. Falls back to the bare name when none exists.</summary>
    internal static string? PrivateKeyFor(string? path)
    {
        if (path is null || !path.EndsWith(".pub", StringComparison.OrdinalIgnoreCase))
            return path;
        var stem = path[..^4];
        return PrivateKeyExtensions.Select(extension => stem + extension).FirstOrDefault(File.Exists) ?? stem;
    }

    /// <summary>False when the session's SSH2 authentication list leaves out public keys.</summary>
    private static bool OffersPublicKey(string content) =>
        GetStringValue(content, "SSH2 Authentications V2") is not { Length: > 0 } methods
        || methods.Split(',').Any(method => method.Trim().Equals("publickey", StringComparison.OrdinalIgnoreCase));

    private static bool UsesGlobalKey(string content)
    {
        var enabled = false;
        foreach (var line in content.Split('\n'))
            if (TryParseLine(line.Trim(), out var kind, out var key, out var value)
                && kind == 'D' && key == "Use Global Public Key")
                enabled = int.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var flag)
                    && flag != 0;
        return enabled;
    }

    private static string? GetStringValue(string iniContent, string expectedKey)
    {
        string? result = null;
        foreach (var rawLine in iniContent.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (TryParseLine(line, out var kind, out var key, out var value)
                && kind == 'S'
                && key == expectedKey)
            {
                result = value;
            }
        }
        return result;
    }

    /// <summary>Matches lines of the shape X:"Key"=Value; anything else is ignored.</summary>
    private static bool TryParseLine(string line, out char kind, out string key, out string value)
    {
        kind = default;
        key = value = "";

        if (line.Length < 5 || line[1] != ':' || line[2] != '"')
            return false;

        var closingQuote = line.IndexOf('"', 3);
        if (closingQuote < 0 || closingQuote + 1 >= line.Length || line[closingQuote + 1] != '=')
            return false;

        kind = char.ToUpperInvariant(line[0]);
        key = line[3..closingQuote];
        value = line[(closingQuote + 2)..];
        return true;
    }

    /// <summary>Forwards to <see cref="SessionImportCommitter.IsDuplicate"/>.</summary>
    public static bool IsDuplicate(SessionStore store, ImportCandidate candidate) =>
        SessionImportCommitter.IsDuplicate(store, candidate);

    /// <summary>Forwards to <see cref="SessionImportCommitter.Commit"/>.</summary>
    public static (int Imported, int Duplicates) Commit(SessionStore store, IEnumerable<ImportCandidate> selected,
        SshKeyStore? keys = null, Identities.ImportIdentityPlan? plan = null, IdentityStore? identities = null) =>
        SessionImportCommitter.Commit(store, selected, keys, plan, identities);
}
