using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
using OmlTerminal.Core.Models;

namespace OmlTerminal.Core.Persistence;

/// <summary>One file offered for import. <paramref name="Path"/> keeps whatever folders the browser or zip gave it.</summary>
public sealed record ImportFile(string Path, byte[] Content);

/// <summary>What was found in a set of files: the sessions, and every file or entry that gave nothing, with why.</summary>
public sealed record ImportOutcome(IReadOnlyList<ImportResult> Sessions, IReadOnlyList<string> Skipped, IReadOnlyList<string> Sources);

/// <summary>
/// Reads saved sessions from other terminal programs without being told which program wrote them: SecureCRT (session
/// files, a Sessions folder, or the XML settings export), MobaXterm, PuTTY (.reg export or the files PuTTY keeps on
/// Linux), SuperPuTTY, mRemoteNG, OpenSSH config, Windows .rdp files, CSV, and OML Terminal's own sessions.json.
/// A zip of any of these works too. Files are treated as hostile: no XML DTDs, bounded zip expansion, names cleaned.
/// </summary>
public static class SessionImport
{
    public const int MaxFiles = 5000;
    public const int MaxFileBytes = 8 * 1024 * 1024;
    public const long MaxTotalBytes = 48L * 1024 * 1024;
    public const int MaxSessions = 10_000;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, Converters = { new JsonStringEnumConverter() } };

    private sealed class Bag
    {
        public List<ImportResult> Sessions { get; } = [];
        public List<string> Skipped { get; } = [];
        public SortedSet<string> Sources { get; } = new(StringComparer.Ordinal);
        public long Bytes;
        public int Files;
    }

    public static ImportOutcome Read(IEnumerable<ImportFile> files, string configPassphrase = "")
    {
        var bag = new Bag();
        foreach (var file in files) Take(bag, file, configPassphrase, insideZip: false);

        var clean = new List<ImportResult>();
        foreach (var result in bag.Sessions)
        {
            if (clean.Count >= MaxSessions) { bag.Skipped.Add($"Only the first {MaxSessions} sessions are read."); break; }
            var p = result.Profile;
            p.Name = CleanText(p.Name, 128);
            p.Folder = CleanFolder(p.Folder);
            p.Host = CleanText(p.Host, 255);
            p.Username = CleanText(p.Username, 128);
            p.Engine = TransportEngine.BuiltIn;
            p.CredentialId = null;
            var errors = p.Validate();
            if (errors.Count > 0) bag.Skipped.Add($"{(p.Name.Length > 0 ? p.Name : "(unnamed)")}: {string.Join(" ", errors)}");
            else clean.Add(result);
        }
        return new ImportOutcome(clean, bag.Skipped, bag.Sources.ToList());
    }

    /// <summary>Reads files and folders from disk, as the desktop apps are given them. A folder is walked without
    /// following links, within the same limits as an upload.</summary>
    public static ImportOutcome ReadPaths(IEnumerable<string> paths, string configPassphrase = "")
    {
        var files = new List<ImportFile>();
        var left = new List<string>();
        long total = 0;
        var walk = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, MaxRecursionDepth = 16 };
        foreach (var path in paths)
        {
            var folder = Directory.Exists(path) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : null;
            foreach (var file in folder is null ? [path] : Directory.EnumerateFiles(folder, "*", walk))
            {
                if (files.Count >= MaxFiles || total >= MaxTotalBytes) { left.Add("Some files are left out: there are too many to read at once."); return With(Read(files, configPassphrase), left); }
                try
                {
                    var size = new FileInfo(file).Length;
                    if (size > MaxFileBytes) { left.Add($"{Path.GetFileName(file)}: too large."); continue; }
                    var name = folder is null ? Path.GetFileName(file) : Path.Combine(Path.GetFileName(folder), Path.GetRelativePath(folder, file));
                    files.Add(new ImportFile(name, File.ReadAllBytes(file)));
                    total += size;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { left.Add($"{Path.GetFileName(file)}: could not be read."); }
            }
        }
        return With(Read(files, configPassphrase), left);

        static ImportOutcome With(ImportOutcome outcome, List<string> more) => outcome with { Skipped = [.. more, .. outcome.Skipped] };
    }

    private static void Take(Bag bag, ImportFile file, string passphrase, bool insideZip)
    {
        var path = (file.Path ?? "").Replace('\\', '/');
        var name = path.Split('/').LastOrDefault() ?? "";
        if (++bag.Files > MaxFiles) { if (bag.Files == MaxFiles + 1) bag.Skipped.Add($"Only the first {MaxFiles} files are read."); return; }
        if (file.Content.Length > MaxFileBytes) { bag.Skipped.Add($"{name}: too large."); return; }
        if (!insideZip && file.Content.Length > 4 && file.Content[0] == 'P' && file.Content[1] == 'K' && file.Content[2] == 3 && file.Content[3] == 4)
        {
            Unzip(bag, file, passphrase);
            return;
        }
        if ((bag.Bytes += file.Content.Length) > MaxTotalBytes) { bag.Skipped.Add($"{name}: left out, the files together are too large."); return; }

        try
        {
            var text = Decode(file.Content);
            var found = Detect(bag, path, name, text, passphrase);
            if (found is null) bag.Skipped.Add($"{name}: not a session file this can read.");
            else
            {
                var (source, sessions) = found.Value;
                if (sessions.Count > 0) { bag.Sessions.AddRange(sessions); bag.Sources.Add(source); }
                else if (!IsHousekeeping(name)) bag.Skipped.Add($"{name}: {source} file with no sessions that can be used.");
            }
        }
        catch (Exception e) when (e is ImportException or XmlException or JsonException or FormatException or ArgumentException or InvalidOperationException)
        {
            bag.Skipped.Add($"{name}: {(e is XmlException ? "the XML could not be read." : e.Message)}");
        }
    }

    private static bool IsHousekeeping(string name) =>
        name.Equals("__FolderData__.ini", StringComparison.OrdinalIgnoreCase) || name.Equals("Default.ini", StringComparison.OrdinalIgnoreCase)
        || name.Equals("Default%20Settings", StringComparison.OrdinalIgnoreCase);

    private static void Unzip(Bag bag, ImportFile file, string passphrase)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(file.Content), ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/') || entry.FullName.StartsWith("__MACOSX/", StringComparison.Ordinal)) continue;
                if (bag.Files >= MaxFiles || bag.Bytes >= MaxTotalBytes) { bag.Skipped.Add($"{file.Path}: the rest of the zip is left out, it is too large."); return; }
                // The size in a zip header is only a claim, so the entry is read with a hard stop.
                using var stream = entry.Open();
                var copy = new MemoryStream();
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0 && copy.Length <= MaxFileBytes) copy.Write(buffer, 0, read);
                Take(bag, new ImportFile(entry.FullName, copy.ToArray()), passphrase, insideZip: true);
            }
        }
        catch (InvalidDataException) { bag.Skipped.Add($"{file.Path}: the zip is damaged or password protected."); }
    }

    private static (string Source, List<ImportResult> Sessions)? Detect(Bag bag, string path, string name, string text, string passphrase)
    {
        var head = text.TrimStart('﻿', ' ', '\t', '\r', '\n');
        var ext = Path.GetExtension(name).ToLowerInvariant();

        if (ext == ".mobaconf" && MobaXtermImporter.IsEncryptedExport(head) || head.StartsWith("_@", StringComparison.Ordinal))
            throw new ImportException("this MobaXterm export is encrypted. Export it again without a master password, or use MobaXterm.ini.");
        if (head.StartsWith('<')) return FromXml(head, passphrase);
        if (head.StartsWith("Windows Registry Editor", StringComparison.Ordinal) || head.StartsWith("REGEDIT4", StringComparison.Ordinal))
            return ("PuTTY", FromRegistryExport(head));
        if (HasLine(head, "[Bookmarks")) return ("MobaXterm", MobaXtermImporter.Parse(head));
        if (head.StartsWith("S:\"", StringComparison.Ordinal) || head.StartsWith("D:\"", StringComparison.Ordinal) || HasLine(head, "S:\"Protocol Name\"") || HasLine(head, "S:\"Hostname\""))
            return ("SecureCRT", FromSecureCrtFile(path, name, text, passphrase));
        if (HasLine(head, "HostName=") && HasLine(head, "Protocol=")) return ("PuTTY", FromPuttyFile(name, head));
        if (ext == ".rdp" || HasLine(head, "full address:s:")) return ("Remote Desktop", FromRdp(name, head));
        if (ext == ".json" && head.StartsWith('['))
            return ("OML Terminal", (JsonSerializer.Deserialize<List<SessionProfile>>(head, Json) ?? []).Where(s => s is not null).Select(FromSaved).ToList());
        if (ext == ".csv") return ("CSV", SessionCsv.Import(head).Select(p => new ImportResult(p)).ToList());
        if (LooksLikeSshConfig(name, head)) return ("OpenSSH", FromSshConfig(head));
        if (IsHousekeeping(name)) return ("SecureCRT", []);
        return null;
    }

    private static bool HasLine(string text, string start) =>
        text.StartsWith(start, StringComparison.OrdinalIgnoreCase) || text.Contains("\n" + start, StringComparison.OrdinalIgnoreCase);

    /// <summary>UTF-8 or UTF-16 by byte-order mark, then strict UTF-8, then the single-byte Windows files older tools write.</summary>
    public static string Decode(byte[] content)
    {
        if (content is [0xEF, 0xBB, 0xBF, ..]) return Encoding.UTF8.GetString(content, 3, content.Length - 3);
        if (content is [0xFF, 0xFE, ..]) return Encoding.Unicode.GetString(content, 2, content.Length - 2);
        if (content is [0xFE, 0xFF, ..]) return Encoding.BigEndianUnicode.GetString(content, 2, content.Length - 2);
        try { return new UTF8Encoding(false, true).GetString(content); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(content); }
    }

    /// <summary>A saved password that only the machine which wrote it could open is useless here, so it is dropped.</summary>
    private static ImportResult FromSaved(SessionProfile p)
    {
        string? note = null;
        foreach (var secret in new[] { p.Password, p.EnablePassword, p.JumpPassword, p.PrivateKeyPassphrase })
            if (SecretProtector.IsProtected(secret) || LocalSecret.IsProtected(secret)) note = "saved password belongs to the other computer - enter it again";
        if (SecretProtector.IsProtected(p.Password) || LocalSecret.IsProtected(p.Password)) p.Password = "";
        if (SecretProtector.IsProtected(p.EnablePassword) || LocalSecret.IsProtected(p.EnablePassword)) p.EnablePassword = "";
        if (SecretProtector.IsProtected(p.JumpPassword) || LocalSecret.IsProtected(p.JumpPassword)) p.JumpPassword = "";
        if (SecretProtector.IsProtected(p.PrivateKeyPassphrase) || LocalSecret.IsProtected(p.PrivateKeyPassphrase)) p.PrivateKeyPassphrase = "";
        p.Id = Guid.NewGuid();
        p.Name ??= ""; p.Host ??= ""; p.Folder ??= ""; p.Username ??= "";
        return new ImportResult(p, note);
    }

    // ---------- XML: SecureCRT export, SuperPuTTY, mRemoteNG ----------

    private static (string, List<ImportResult>)? FromXml(string text, string passphrase)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxFileBytes };
        XDocument doc;
        using (var reader = XmlReader.Create(new StringReader(text), settings)) doc = XDocument.Load(reader);
        var root = doc.Root;
        if (root is null) return null;
        return root.Name.LocalName switch
        {
            "VanDyke" => ("SecureCRT", FromSecureCrtXml(root, passphrase)),
            "ArrayOfSessionData" or "SessionData" => ("SuperPuTTY", FromSuperPutty(root)),
            "Connections" => ("mRemoteNG", FromMRemoteNg(root)),
            _ => null,
        };
    }

    private static List<ImportResult> FromSecureCrtXml(XElement root, string passphrase)
    {
        var results = new List<ImportResult>();
        var sessions = root.Elements("key").FirstOrDefault(k => (string?)k.Attribute("name") == "Sessions");
        if (sessions is not null) Walk(sessions, "SecureCRT", 0);
        return results;

        void Walk(XElement key, string folder, int depth)
        {
            if (depth > 32) return;
            foreach (var child in key.Elements("key"))
            {
                var name = (string?)child.Attribute("name") ?? "";
                var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var value in child.Elements().Where(e => e.Name.LocalName is "string" or "dword"))
                    if ((string?)value.Attribute("name") is { } field)
                        // The XML writes numbers in decimal; the session files write them in hexadecimal.
                        fields[field] = value.Name.LocalName == "dword" && long.TryParse(value.Value, out var number) ? number.ToString("x8") : value.Value;
                if (fields.ContainsKey("Protocol Name") || fields.ContainsKey("Hostname"))
                {
                    if (!(depth == 0 && name == "Default")) results.AddRange(SecureCrtImporter.FromFields(fields, name, folder, passphrase));
                }
                else Walk(child, folder + "/" + name, depth + 1);
            }
        }
    }

    private static List<ImportResult> FromSuperPutty(XElement root)
    {
        var results = new List<ImportResult>();
        foreach (var node in root.DescendantsAndSelf().Where(e => e.Name.LocalName == "SessionData").Take(MaxSessions + 1))
        {
            string Get(string key) => ((string?)node.Attribute(key) ?? node.Elements().FirstOrDefault(e => e.Name.LocalName == key)?.Value ?? "").Trim();
            var protocol = Get("Proto").ToLowerInvariant() switch
            {
                "ssh" or "ssh2" or "" => ProtocolKind.Ssh,
                "telnet" or "raw" or "rlogin" => ProtocolKind.Telnet,
                "serial" => ProtocolKind.Serial,
                "rdp" => ProtocolKind.Rdp,
                "vnc" => ProtocolKind.Vnc,
                _ => (ProtocolKind?)null,
            };
            if (protocol is not { } kind) continue; // local shells such as Cygwin or Mintty are not remote sessions
            var id = Get("SessionId").Replace('\\', '/');
            var parts = id.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var name = Get("SessionName");
            if (name.Length == 0) name = parts.LastOrDefault() ?? Get("Host");
            var p = new SessionProfile
            {
                Name = name,
                Folder = string.Join('/', parts.Length > 1 ? parts[..^1].Prepend("SuperPuTTY") : ["SuperPuTTY"]),
                Protocol = kind,
                Host = Get("Host"),
                Username = Get("Username"),
                Port = int.TryParse(Get("Port"), out var port) && port is > 0 and <= 65535 ? port : SessionProfile.DefaultPortFor(kind),
            };
            if (kind == ProtocolKind.Serial) { p.SerialPortName = p.Host; p.Host = ""; p.BaudRate = p.Port > 0 ? p.Port : 9600; p.Port = 0; }
            // SuperPuTTY keeps extra plink arguments here, and people put "-pw secret" in them. None of it is copied.
            var extra = Get("ExtraArgs").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var note = extra.Any(a => a is "-pw" or "-pwfile") ? "a password on the PuTTY command line was left out - enter it again"
                : extra.Length > 0 ? "extra PuTTY arguments were not copied" : null;
            if (p.Username.Length == 0 && Array.IndexOf(extra, "-l") is var at and >= 0 && at + 1 < extra.Length) p.Username = extra[at + 1];
            results.Add(new ImportResult(p, note));
        }
        return results;
    }

    private static List<ImportResult> FromMRemoteNg(XElement root)
    {
        if (string.Equals((string?)root.Attribute("FullFileEncryption"), "true", StringComparison.OrdinalIgnoreCase))
            throw new ImportException("this mRemoteNG file is fully encrypted. Save it again without full file encryption.");
        var results = new List<ImportResult>();
        Walk(root, "mRemoteNG", 0);
        return results;

        void Walk(XElement parent, string folder, int depth)
        {
            if (depth > 32) return;
            foreach (var node in parent.Elements().Where(e => e.Name.LocalName == "Node"))
            {
                string Get(string key) => ((string?)node.Attribute(key) ?? "").Trim();
                if (Get("Type") == "Container") { Walk(node, folder + "/" + Get("Name"), depth + 1); continue; }
                var protocol = Get("Protocol").ToUpperInvariant() switch
                {
                    "SSH1" or "SSH2" => ProtocolKind.Ssh,
                    "TELNET" or "RAW" or "RLOGIN" => ProtocolKind.Telnet,
                    "RDP" => ProtocolKind.Rdp,
                    "VNC" => ProtocolKind.Vnc,
                    _ => (ProtocolKind?)null,
                };
                if (protocol is not { } kind) continue;
                var p = new SessionProfile
                {
                    Name = Get("Name"), Folder = folder, Protocol = kind, Host = Get("Hostname"), Username = Get("Username"),
                    Port = int.TryParse(Get("Port"), out var port) && port is > 0 and <= 65535 ? port : SessionProfile.DefaultPortFor(kind),
                    Notes = CleanText(Get("Descr"), 500),
                };
                if (p.Name.Length == 0) p.Name = p.Host;
                results.Add(new ImportResult(p, Get("Password").Length > 0 ? "mRemoteNG passwords are not copied - enter it again" : null));
            }
        }
    }

    // ---------- PuTTY ----------

    private static List<ImportResult> FromRegistryExport(string text)
    {
        var results = new List<ImportResult>();
        string? session = null;
        var values = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        void Flush()
        {
            if (session is not null && PuttySessionImporter.FromValues(session, n => values.GetValueOrDefault(n)) is { } s) results.Add(FromPutty(s));
            session = null;
            values.Clear();
        }

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                Flush();
                var key = line.Trim('[', ']');
                var at = key.IndexOf(@"\PuTTY\Sessions\", StringComparison.OrdinalIgnoreCase);
                if (at >= 0 && !key.StartsWith('-')) session = key[(at + @"\PuTTY\Sessions\".Length)..];
                continue;
            }
            if (session is null || !line.StartsWith('"')) continue;
            var split = line.IndexOf("\"=", 1, StringComparison.Ordinal);
            if (split < 0) continue;
            var name = line[1..split];
            var value = line[(split + 2)..];
            if (value.StartsWith("dword:", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(value[6..], System.Globalization.NumberStyles.HexNumber, null, out var number)) values[name] = number;
            }
            else if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') values[name] = value[1..^1].Replace("\\\"", "\"").Replace(@"\\", @"\");
        }
        Flush();
        return results;
    }

    private static List<ImportResult> FromPuttyFile(string name, string text)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var eq = line.IndexOf('=');
            if (eq > 0) values[line[..eq]] = int.TryParse(line[(eq + 1)..], out var i) ? i : line[(eq + 1)..];
        }
        return PuttySessionImporter.FromValues(name, n => values.GetValueOrDefault(n)) is { } s ? [FromPutty(s)] : [];
    }

    private static ImportResult FromPutty(PuttySessionImporter.ImportedSession s)
    {
        s.Profile.Folder = "PuTTY";
        string? note = null;
        if (s.KeyNeedsConversion) note = "uses a .ppk key: export it as OpenSSH in PuTTYgen and upload it";
        else if (s.Profile.AuthMethod == SshAuthMethod.PrivateKey) note = "upload the private key file, it stays on your computer";
        return new ImportResult(s.Profile, note);
    }

    // ---------- SecureCRT session files ----------

    private static List<ImportResult> FromSecureCrtFile(string path, string name, string text, string passphrase)
    {
        if (IsHousekeeping(name)) return [];
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var at = Array.FindLastIndex(parts, p => p.Equals("Sessions", StringComparison.OrdinalIgnoreCase));
        // With a "Sessions" folder in the path everything below it is the tree; otherwise the folders given are.
        var folders = parts.Length > 1 ? parts[(at + 1)..^1] : [];
        var session = name.EndsWith(".ini", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        return SecureCrtImporter.FromFields(SecureCrtImporter.ParseFields(text), session, string.Join('/', folders.Prepend("SecureCRT")), passphrase);
    }

    // ---------- OpenSSH config and Remote Desktop files ----------

    private static bool LooksLikeSshConfig(string name, string text) =>
        (name.Equals("config", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".sshconfig", StringComparison.OrdinalIgnoreCase)
         || name.Equals("ssh_config", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".conf", StringComparison.OrdinalIgnoreCase))
        && text.Split('\n').Any(l => l.TrimStart().StartsWith("Host ", StringComparison.OrdinalIgnoreCase))
        && text.Split('\n').Any(l => l.TrimStart().StartsWith("HostName", StringComparison.OrdinalIgnoreCase));

    private static List<ImportResult> FromSshConfig(string text)
    {
        var results = new List<ImportResult>();
        string[] aliases = [];
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Flush()
        {
            foreach (var alias in aliases.Where(a => a.IndexOfAny(['*', '?', '!']) < 0))
            {
                var p = new SessionProfile
                {
                    Name = alias, Folder = "OpenSSH", Protocol = ProtocolKind.Ssh,
                    Host = values.GetValueOrDefault("HostName", alias).Replace("%h", alias),
                    Username = values.GetValueOrDefault("User", ""),
                    Port = int.TryParse(values.GetValueOrDefault("Port"), out var port) && port is > 0 and <= 65535 ? port : 22,
                };
                string? note = null;
                if (values.GetValueOrDefault("IdentityFile") is { Length: > 0 } key)
                {
                    p.Notes = "Key file on the old computer: " + CleanText(key, 200);
                    note = "uses a private key: upload it and choose it on the session";
                }
                if (values.GetValueOrDefault("ProxyJump") is { Length: > 0 } jump && !jump.Equals("none", StringComparison.OrdinalIgnoreCase))
                    note = "goes through a jump host (" + CleanText(jump, 100) + "): set it on the session";
                results.Add(new ImportResult(p, note));
            }
            aliases = [];
            values.Clear();
        }

        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var split = line.IndexOfAny([' ', '\t', '=']);
            if (split < 0) continue;
            var key = line[..split];
            var value = line[(split + 1)..].Trim().TrimStart('=').Trim().Trim('"');
            if (key.Equals("Host", StringComparison.OrdinalIgnoreCase)) { Flush(); aliases = value.Split(' ', StringSplitOptions.RemoveEmptyEntries); }
            else if (key.Equals("Match", StringComparison.OrdinalIgnoreCase)) Flush();
            else if (aliases.Length > 0) values.TryAdd(key, value);
        }
        Flush();
        return results;
    }

    private static List<ImportResult> FromRdp(string name, string text)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
        {
            var parts = line.Split(':', 3);
            if (parts.Length == 3) values[parts[0].Trim()] = parts[2].Trim();
        }
        if (values.GetValueOrDefault("full address") is not { Length: > 0 } address) return [];
        var port = int.TryParse(values.GetValueOrDefault("server port"), out var sp) && sp is > 0 and <= 65535 ? sp : 3389;
        var colon = address.LastIndexOf(':');
        if (colon > 0 && address.IndexOf(':') == colon && int.TryParse(address[(colon + 1)..], out var ap) && ap is > 0 and <= 65535) { port = ap; address = address[..colon]; }
        var title = name.EndsWith(".rdp", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        return [new ImportResult(new SessionProfile
        {
            Name = title.Length > 0 ? title : address, Folder = "Remote Desktop", Protocol = ProtocolKind.Rdp,
            Host = address.Trim('[', ']'), Port = port, Username = values.GetValueOrDefault("username", ""),
        }, values.ContainsKey("password 51") ? "the saved Windows password is not copied - enter it again" : null)];
    }

    // ---------- cleaning ----------

    private static string CleanText(string? value, int max)
    {
        var text = new string((value ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return text.Length > max ? text[..max] : text;
    }

    /// <summary>A folder path from a file is only a label, but it is kept tidy: no empty, dot or control parts.</summary>
    public static string CleanFolder(string? folder) => string.Join('/', (folder ?? "").Replace('\\', '/').Split('/')
        .Select(part => CleanText(part, 64)).Where(part => part.Length > 0 && part != "." && part != "..").Take(12));
}
