using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using OmlTerminal.Core.Models;
using OmlTerminal.Core.Persistence;

namespace OmlTerminal.Core.Tests;

public class SessionImportTests
{
    private static ImportFile File(string path, string text) => new(path, Encoding.UTF8.GetBytes(text));

    private static ImportOutcome Read(params ImportFile[] files) => SessionImport.Read(files);

    private const string SecureCrtIni = "S:\"Hostname\"=10.1.1.1\nS:\"Protocol Name\"=SSH2\nS:\"Username\"=admin\nD:\"[SSH2] Port\"=000008ae\n";

    [Fact]
    public void SecureCrt_FolderUploadKeepsTheTree()
    {
        var r = Read(File("Config/Sessions/DC1/Core/SW1.ini", SecureCrtIni), File("Config/Sessions/__FolderData__.ini", "S:\"x\"=1\n"));
        var p = Assert.Single(r.Sessions).Profile;
        Assert.Equal(("SW1", "SecureCRT/DC1/Core", "10.1.1.1", 2222, "admin"), (p.Name, p.Folder, p.Host, p.Port, p.Username));
        Assert.Empty(r.Skipped);
    }

    [Fact]
    public void SecureCrt_SerialSpeedIsReadAsHexadecimal()
    {
        var r = Read(File("Console.ini", "S:\"Protocol Name\"=Serial\nS:\"Serial Port\"=COM3\nD:\"Baud Rate\"=00002580\n"));
        Assert.Equal(("COM3", 9600), (r.Sessions[0].Profile.SerialPortName, r.Sessions[0].Profile.BaudRate));
    }

    [Fact]
    public void SecureCrt_XmlExport()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <VanDyke version="3.0"><key name="Sessions">
              <key name="Default"><string name="Protocol Name">SSH2</string><string name="Hostname"></string></key>
              <key name="Branch"><key name="R1">
                <string name="Protocol Name">SSH2</string><string name="Hostname">192.0.2.1</string>
                <string name="Username">net</string><dword name="[SSH2] Port">2022</dword>
              </key></key>
              <key name="Console"><string name="Protocol Name">Telnet</string><string name="Hostname">192.0.2.9</string><dword name="Port">23</dword></key>
            </key></VanDyke>
            """;
        var r = Read(File("export.xml", xml));
        Assert.Equal(2, r.Sessions.Count);
        var p = r.Sessions[0].Profile;
        Assert.Equal(("R1", "SecureCRT/Branch", "192.0.2.1", 2022, "net"), (p.Name, p.Folder, p.Host, p.Port, p.Username));
        Assert.Equal((ProtocolKind.Telnet, "SecureCRT"), (r.Sessions[1].Profile.Protocol, r.Sessions[1].Profile.Folder));
    }

    [Fact]
    public void Putty_RegistryExportInUtf16()
    {
        const string reg = "Windows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\Software\\SimonTatham\\PuTTY\\Sessions\\Default%20Settings]\r\n\"HostName\"=\"\"\r\n\r\n"
            + "[HKEY_CURRENT_USER\\Software\\SimonTatham\\PuTTY\\Sessions\\Core%20Router]\r\n\"HostName\"=\"10.2.2.2\"\r\n\"Protocol\"=\"ssh\"\r\n\"PortNumber\"=dword:000008ae\r\n"
            + "\"UserName\"=\"ops\"\r\n\"PublicKeyFile\"=\"C:\\\\keys\\\\id.ppk\"\r\n\r\n"
            + "[HKEY_CURRENT_USER\\Software\\SimonTatham\\PuTTY\\Sessions\\Console]\r\n\"Protocol\"=\"serial\"\r\n\"SerialLine\"=\"COM4\"\r\n\"SerialSpeed\"=dword:0001c200\r\n";
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes(reg)).ToArray();
        var r = SessionImport.Read([new ImportFile("putty.reg", bytes)]);
        Assert.Equal(2, r.Sessions.Count);
        var p = r.Sessions[0].Profile;
        Assert.Equal(("Core Router", "PuTTY", "10.2.2.2", 2222, "ops"), (p.Name, p.Folder, p.Host, p.Port, p.Username));
        Assert.Contains(".ppk", r.Sessions[0].Note);
        Assert.Equal(115200, r.Sessions[1].Profile.BaudRate);
    }

    [Fact]
    public void Putty_UnixSessionFile()
    {
        var r = Read(File("sessions/lab%20sw", "HostName=10.3.3.3\nProtocol=telnet\nPortNumber=23\n"));
        Assert.Equal(("lab sw", ProtocolKind.Telnet, "10.3.3.3"), (r.Sessions[0].Profile.Name, r.Sessions[0].Profile.Protocol, r.Sessions[0].Profile.Host));
    }

    [Fact]
    public void SuperPutty_FoldersAndNoPasswordFromTheCommandLine()
    {
        const string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <ArrayOfSessionData>
              <SessionData SessionId="DC/Leaf/leaf1" SessionName="leaf1" Host="10.4.4.4" Port="22" Proto="SSH" Username="" ExtraArgs="-l admin -pw Sup3rSecret" />
              <SessionData SessionId="shell" SessionName="shell" Host="" Port="0" Proto="Cygterm" />
              <SessionData><SessionId>win</SessionId><SessionName>win</SessionName><Host>10.4.4.9</Host><Port>3389</Port><Proto>RDP</Proto></SessionData>
            </ArrayOfSessionData>
            """;
        var r = Read(File("Sessions.XML", xml));
        Assert.Equal(2, r.Sessions.Count);
        var p = r.Sessions[0].Profile;
        Assert.Equal(("leaf1", "SuperPuTTY/DC/Leaf", "10.4.4.4", "admin", ""), (p.Name, p.Folder, p.Host, p.Username, p.Password));
        Assert.Contains("left out", r.Sessions[0].Note);
        Assert.DoesNotContain("Sup3rSecret", System.Text.Json.JsonSerializer.Serialize(r));
        Assert.Equal(ProtocolKind.Rdp, r.Sessions[1].Profile.Protocol);
    }

    [Fact]
    public void MRemoteNg_ContainersBecomeFolders()
    {
        const string xml = """
            <mrng:Connections xmlns:mrng="http://mremoteng.org" FullFileEncryption="false">
              <Node Name="Lab" Type="Container"><Node Name="fw" Type="Connection" Hostname="10.5.5.5" Protocol="SSH2" Port="22" Username="a" Password="blob==" /></Node>
            </mrng:Connections>
            """;
        var r = Read(File("confCons.xml", xml));
        Assert.Equal(("fw", "mRemoteNG/Lab", ""), (r.Sessions[0].Profile.Name, r.Sessions[0].Profile.Folder, r.Sessions[0].Profile.Password));
        Assert.NotNull(r.Sessions[0].Note);
    }

    [Fact]
    public void OpenSsh_And_Rdp()
    {
        var r = Read(
            File(".ssh/config", "Host *\n  User fallback\nHost core core2\n  HostName 10.6.6.6\n  User ops\n  Port 2200\n  IdentityFile ~/.ssh/id_ed25519\n"),
            File("Jump Box.rdp", "full address:s:10.6.6.7:3390\nusername:s:LAB\\admin\npassword 51:b:0102\n"));
        Assert.Equal(["core", "core2", "Jump Box"], r.Sessions.Select(s => s.Profile.Name));
        Assert.Equal(("10.6.6.6", 2200, "ops"), (r.Sessions[0].Profile.Host, r.Sessions[0].Profile.Port, r.Sessions[0].Profile.Username));
        Assert.Equal(("10.6.6.7", 3390, "LAB\\admin"), (r.Sessions[2].Profile.Host, r.Sessions[2].Profile.Port, r.Sessions[2].Profile.Username));
    }

    [Fact]
    public void MobaXterm_AnsiFileAndEscapedCharacters()
    {
        var bytes = Encoding.Latin1.GetBytes("[Bookmarks]\r\nSubRep=Z\u00fcrich\r\nImgNum=42\r\nsw= #109#0%10.7.7.7%22%adm__DIEZE__1%\r\n");
        var r = SessionImport.Read([new ImportFile("MobaXterm.ini", bytes)]);
        Assert.Equal(("MobaXterm/Z\u00fcrich", "adm#1"), (r.Sessions[0].Profile.Folder, r.Sessions[0].Profile.Username));
    }

    [Fact]
    public void MobaXterm_EncryptedExportSaysWhatToDo()
    {
        var r = Read(File("x.mobaconf", "_@abcdef"));
        Assert.Empty(r.Sessions);
        Assert.Contains("master password", Assert.Single(r.Skipped));
    }

    [Fact]
    public void Zip_OfMixedFiles()
    {
        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        {
            void Add(string name, string text) { using var w = new StreamWriter(zip.CreateEntry(name).Open()); w.Write(text); }
            Add("Sessions/Site A/R1.ini", SecureCrtIni);
            Add("readme.txt", "hello");
        }
        var r = SessionImport.Read([new ImportFile("backup.zip", stream.ToArray())]);
        Assert.Equal("SecureCRT/Site A", Assert.Single(r.Sessions).Profile.Folder);
        Assert.Contains(r.Skipped, s => s.StartsWith("readme.txt"));
    }

    [Fact]
    public void Hostile_XmlEntitiesZipBombAndDotFolders()
    {
        var xml = "<?xml version=\"1.0\"?><!DOCTYPE a [<!ENTITY x SYSTEM \"file:///etc/passwd\">]><ArrayOfSessionData><SessionData SessionName=\"&x;\" Host=\"h\" /></ArrayOfSessionData>";
        var r = Read(File("Sessions.xml", xml));
        Assert.Empty(r.Sessions);
        Assert.Single(r.Skipped);

        var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            for (var i = 0; i < 20; i++)
            {
                using var w = zip.CreateEntry($"big{i}.ini", CompressionLevel.SmallestSize).Open();
                w.Write(new byte[6 * 1024 * 1024]);
            }
        var bomb = SessionImport.Read([new ImportFile("bomb.zip", stream.ToArray())]);
        Assert.Empty(bomb.Sessions);
        Assert.Contains(bomb.Skipped, s => s.Contains("too large"));

        var dots = Read(File("Sessions/../../etc/x.ini", SecureCrtIni));
        Assert.DoesNotContain("..", dots.Sessions[0].Profile.Folder);
    }

    [Fact]
    public void Csv_And_AUtf8RegistryExport()
    {
        var r = Read(
            File("list.csv", "Name,Folder,Protocol,Host,Port,Username\ncsv1,Site,Ssh,10.9.0.1,22,a\n"),
            File("p.reg", "REGEDIT4\n\n[HKEY_CURRENT_USER\\Software\\SimonTatham\\PuTTY\\Sessions\\u8]\n\"HostName\"=\"10.9.0.2\"\n\"Protocol\"=\"ssh\"\n"));
        Assert.Equal(["csv1", "u8"], r.Sessions.Select(s => s.Profile.Name));
        Assert.Equal(["CSV", "PuTTY"], r.Sources);
    }

    [Fact]
    public void ReadPaths_WalksAFolderFromDisk()
    {
        var root = Directory.CreateTempSubdirectory("oml-import").FullName;
        var sessions = Directory.CreateDirectory(Path.Combine(root, "Sessions", "Lab")).Parent!.FullName;
        System.IO.File.WriteAllText(Path.Combine(sessions, "Lab", "R9.ini"), SecureCrtIni);
        if (!OperatingSystem.IsWindows()) Directory.CreateSymbolicLink(Path.Combine(sessions, "loop"), root);
        var r = SessionImport.ReadPaths([sessions, Path.Combine(root, "missing.xml")]);
        Assert.Equal("SecureCRT/Lab", Assert.Single(r.Sessions).Profile.Folder);
        Assert.Contains(r.Skipped, s => s.StartsWith("missing.xml"));
        Directory.Delete(root, true);
    }

    [Fact]
    public void DesktopJson_DropsPasswordsFromAnotherMachine()
    {
        var r = Read(File("sessions.json", "[{\"Name\":\"a\",\"Host\":\"h\",\"Port\":22,\"Protocol\":\"Ssh\",\"Password\":\"dpapi:v1:AAAA\"}]"));
        Assert.Equal("", r.Sessions[0].Profile.Password);
        Assert.NotNull(r.Sessions[0].Note);
    }
}
