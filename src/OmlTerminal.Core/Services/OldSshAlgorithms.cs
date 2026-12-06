using System.Security.Cryptography;
using Microsoft.DevTunnels.Ssh.Algorithms;
using SshBuffer = Microsoft.DevTunnels.Ssh.Buffer;

namespace OmlTerminal.Core.Services;

// The two SHA-1 algorithms classic Cisco IOS needs from a server, which the SSH library leaves out. Only used when
// the owner of the SFTP server asks for old clients.

/// <summary>diffie-hellman-group14-sha1: the library's own group 14 exchange, hashed with SHA-1.</summary>
internal sealed class Group14Sha1() : KeyExchangeAlgorithm("diffie-hellman-group14-sha1", 2048, "SHA1", 20)
{
    private static readonly DiffieHellman Group14 = new("diffie-hellman-group14-sha256", 2048, "SHA2-256");

    public override IKeyExchange CreateKeyExchange() => new Exchange(Group14.CreateKeyExchange());

    private sealed class Exchange(IKeyExchange group) : IKeyExchange
    {
        public int DigestLength => 20;
        public SshBuffer StartKeyExchange() => group.StartKeyExchange();
        public SshBuffer DecryptKeyExchange(SshBuffer exchangeValue) => group.DecryptKeyExchange(exchangeValue);

        /// <summary>For a key exchange, "signing" is the exchange hash.</summary>
        public void Sign(SshBuffer data, SshBuffer signature) =>
            SHA1.HashData(data.Array.AsSpan(data.Offset, data.Count), signature.Array.AsSpan(signature.Offset, signature.Count));

        public void Dispose() => group.Dispose();
    }
}

/// <summary>
/// Cisco IOS ends its SSH greeting with a bare line feed; the library hangs up unless a carriage return comes before
/// it (OpenSSH accepts both). The first line from the client is completed here. The greeting's own text, which both
/// ends sign, is unchanged, and everything after it passes through untouched.
/// </summary>
internal sealed class GreetingStream(Stream inner) : Stream
{
    private const int LongestGreeting = 255;
    private byte[] _held = [];
    private int _at;
    private bool _greeted;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_greeted)
        {
            var line = new List<byte>();
            var one = new byte[1];
            while (line.Count < LongestGreeting && (line.Count == 0 || line[^1] != '\n') && await inner.ReadAsync(one, cancellationToken) == 1)
                line.Add(one[0]);
            if (line.Count > 0 && line[^1] == '\n' && (line.Count < 2 || line[^2] != '\r')) line.Insert(line.Count - 1, (byte)'\r');
            _held = line.ToArray();
            _greeted = true;
        }
        if (_at >= _held.Length) return await inner.ReadAsync(buffer, cancellationToken);
        var count = Math.Min(buffer.Length, _held.Length - _at);
        _held.AsMemory(_at, count).CopyTo(buffer);
        _at += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => inner.WriteAsync(buffer, cancellationToken);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.WriteAsync(buffer, offset, count, cancellationToken);
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}

/// <summary>ssh-rsa: RSA host key signatures over SHA-1.</summary>
internal sealed class SshRsaSha1() : PublicKeyAlgorithm("ssh-rsa", "ssh-rsa", "SHA1")
{
    private static readonly Rsa Keys = new("ssh-rsa", "SHA2-256");

    public override IKeyPair CreateKeyPair() => Keys.CreateKeyPair();
    public override IKeyPair GenerateKeyPair(int? keySizeInBits = null) => Keys.GenerateKeyPair(keySizeInBits);
    public override ISigner CreateSigner(IKeyPair keyPair) => new Signature((Rsa.KeyPair)keyPair, includePrivate: true);
    public override IVerifier CreateVerifier(IKeyPair keyPair) => new Signature((Rsa.KeyPair)keyPair, includePrivate: false);

    private sealed class Signature : ISigner, IVerifier
    {
        private readonly RSA _rsa;

        public Signature(Rsa.KeyPair key, bool includePrivate)
        {
            _rsa = RSA.Create(key.ExportParameters(includePrivate));
            DigestLength = _rsa.KeySize / 8;
        }

        public int DigestLength { get; }

        public void Sign(SshBuffer data, SshBuffer signature) => _rsa.SignData(data.Array.AsSpan(data.Offset, data.Count),
            signature.Array.AsSpan(signature.Offset, signature.Count), System.Security.Cryptography.HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);

        public bool Verify(SshBuffer data, SshBuffer signature) => _rsa.VerifyData(data.Array.AsSpan(data.Offset, data.Count),
            signature.Array.AsSpan(signature.Offset, signature.Count), System.Security.Cryptography.HashAlgorithmName.SHA1, RSASignaturePadding.Pkcs1);

        public void Dispose() => _rsa.Dispose();
    }
}
