using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Security;

namespace Habilis.Ftp;

/// <summary>
/// Keys of the SSH agent (the Windows service, or a program behind the same pipe such as 1Password). The agent signs;
/// the private key never comes here.
/// </summary>
internal sealed class SshAgent(Func<Stream?> connect)
{
    private const byte RequestIdentities = 11;
    private const byte IdentitiesAnswer = 12;
    private const byte SignRequest = 13;
    private const byte SignResponse = 14;
    private const uint RsaSha256 = 2;
    private const uint RsaSha512 = 4;
    private const int LargestAnswer = 256 * 1024;

    public static SshAgent Default { get; } = new(ConnectDefault);

    /// <summary>The agent's keys; none when no agent runs or it does not answer.</summary>
    public IReadOnlyList<IPrivateKeySource> Keys()
    {
        try
        {
            if (Ask([RequestIdentities]) is not { Length: >= 5 } answer || answer[0] != IdentitiesAnswer)
            {
                return [];
            }

            var keys = new List<IPrivateKeySource>();
            var at = 5;
            for (var left = BinaryPrimitives.ReadUInt32BigEndian(answer.AsSpan(1)); left > 0; left--)
            {
                var blob = ReadString(answer, ref at);
                ReadString(answer, ref at); // the comment
                keys.Add(new AgentKey(this, blob));
            }

            return keys;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or SocketException or ArgumentException)
        {
            return [];
        }
    }

    private byte[] Sign(byte[] key, byte[] data, uint flags)
    {
        var request = new MemoryStream();
        request.WriteByte(SignRequest);
        WriteString(request, key);
        WriteString(request, data);
        WriteNumber(request, flags);
        if (Ask(request.ToArray()) is not { Length: > 5 } answer || answer[0] != SignResponse)
        {
            throw new SshAuthenticationException("The SSH agent did not sign with its key.");
        }

        var at = 1;
        return ReadString(answer, ref at);
    }

    /// <summary>One question, one answer, each with its length before it.</summary>
    private byte[]? Ask(byte[] message)
    {
        using var stream = connect();
        if (stream is null)
        {
            return null;
        }

        WriteString(stream, message);
        stream.Flush();
        var head = new byte[4];
        stream.ReadExactly(head);
        var length = BinaryPrimitives.ReadUInt32BigEndian(head);
        if (length > LargestAnswer)
        {
            throw new IOException("The SSH agent's answer is too long.");
        }

        var answer = new byte[length];
        stream.ReadExactly(answer);
        return answer;
    }

    private static Stream? ConnectDefault()
    {
        if (OperatingSystem.IsWindows())
        {
            const string Name = "openssh-ssh-agent";
            if (!File.Exists(@"\\.\pipe\" + Name))
            {
                return null;
            }

            var pipe = new NamedPipeClientStream(".", Name, PipeDirection.InOut);
            try
            {
                pipe.Connect(2000);
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }

        if (Environment.GetEnvironmentVariable("SSH_AUTH_SOCK") is not { Length: > 0 } path || !File.Exists(path))
        {
            return null;
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(path));
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static byte[] ReadString(byte[] data, ref int at)
    {
        var length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at));
        var value = data.AsSpan(at + 4, length).ToArray();
        at += 4 + length;
        return value;
    }

    private static void WriteNumber(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteString(Stream stream, byte[] value)
    {
        WriteNumber(stream, (uint)value.Length);
        stream.Write(value);
    }

    private sealed class AgentKey : IPrivateKeySource
    {
        public AgentKey(SshAgent agent, byte[] blob)
        {
            var at = 0;
            var type = Encoding.ASCII.GetString(ReadString(blob, ref at));
            HostKeyAlgorithms = type switch
            {
                "ssh-rsa" => [new AgentAlgorithm(agent, "rsa-sha2-512", blob, RsaSha512), new AgentAlgorithm(agent, "rsa-sha2-256", blob, RsaSha256)],
                "ssh-rsa-cert-v01@openssh.com" => [new AgentAlgorithm(agent, "rsa-sha2-512-cert-v01@openssh.com", blob, RsaSha512)],
                _ => [new AgentAlgorithm(agent, type, blob, 0)],
            };
        }

        public IReadOnlyCollection<HostAlgorithm> HostKeyAlgorithms { get; }
    }

    private sealed class AgentAlgorithm(SshAgent agent, string name, byte[] blob, uint flags) : HostAlgorithm(name)
    {
        public override byte[] Data => blob;

        public override byte[] Sign(byte[] data) => agent.Sign(blob, data, flags);

        public override bool VerifySignature(byte[] data, byte[] signature) => throw new NotSupportedException();
    }
}
