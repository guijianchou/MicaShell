using System.Security.Cryptography;
using Renci.SshNet;

namespace TerminalSsh.Core;

internal sealed class TrustedSshConnection<TClient> : IDisposable where TClient : BaseClient
{
    private readonly AuthenticationMethod _authentication;
    private readonly PrivateKeyFile? _key;
    private int _disposed;
    internal TClient Client { get; }

    private TrustedSshConnection(TClient client, AuthenticationMethod authentication, PrivateKeyFile? key)
    {
        Client = client;
        _authentication = authentication;
        _key = key;
    }

    internal static async Task<TrustedSshConnection<TClient>> ConnectAsync(ConnectionProfile profile, Credentials credentials,
        Func<string, string, CancellationToken, Task> verifyHostKey, Func<ConnectionInfo, TClient> factory,
        CancellationToken ct, string? expectedFingerprint = null)
    {
        PrivateKeyFile? key = null;
        AuthenticationMethod? authentication = null;
        TClient? client = null;
        try
        {
            if (profile.Authentication == AuthenticationKind.PrivateKey)
            {
                try
                {
                    if (!string.IsNullOrEmpty(credentials.PrivateKeyContent))
                    {
                        var keyBytes = System.Text.Encoding.UTF8.GetBytes(credentials.PrivateKeyContent);
                        try
                        {
                            using var stream = new MemoryStream(keyBytes, writable: false);
                            key = string.IsNullOrEmpty(credentials.KeyPassphrase)
                                ? new PrivateKeyFile(stream)
                                : new PrivateKeyFile(stream, credentials.KeyPassphrase);
                        }
                        finally { CryptographicOperations.ZeroMemory(keyBytes); }
                    }
                    else
                    {
                        key = string.IsNullOrEmpty(credentials.KeyPassphrase)
                            ? new PrivateKeyFile(Environment.ExpandEnvironmentVariables(profile.PrivateKeyPath))
                            : new PrivateKeyFile(Environment.ExpandEnvironmentVariables(profile.PrivateKeyPath), credentials.KeyPassphrase);
                    }
                    authentication = new PrivateKeyAuthenticationMethod(profile.Username, key);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or
                    Renci.SshNet.Common.SshException or ArgumentException)
                {
                    throw new SshCredentialException(CoreText.Get("Could not read or unlock the private key.", "无法读取或解锁私钥。"), ex);
                }
            }
            else authentication = new PasswordAuthenticationMethod(profile.Username, credentials.Password);

            var connection = new ConnectionInfo(profile.Host, profile.Port, profile.Username, authentication)
            {
                Timeout = TimeSpan.FromSeconds(15), ChannelCloseTimeout = TimeSpan.FromSeconds(1),
                Encoding = System.Text.Encoding.UTF8
            };

            // Never block SSH.NET's synchronous host-key callback on a human dialog.
            // Unknown keys are rejected before authentication, verified after closing
            // that attempt, then pinned for the authenticated connection and rekeys.
            for (var pass = 0; pass < 2; pass++)
            {
                ct.ThrowIfCancellationRequested();
                string? presentedFingerprint = null, presentedKeyType = null;
                client = factory(connection);
                client.KeepAliveInterval = TimeSpan.FromSeconds(profile.KeepAliveSeconds);
                client.HostKeyReceived += (_, e) =>
                {
                    presentedFingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(e.HostKey)).TrimEnd('=');
                    presentedKeyType = e.HostKeyName;
                    e.CanTrust = expectedFingerprint is not null &&
                        string.Equals(expectedFingerprint, presentedFingerprint, StringComparison.Ordinal);
                };
                try
                {
                    await client.ConnectAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    return new(client, authentication, key);
                }
                catch (Exception) when (presentedFingerprint is not null && expectedFingerprint is null && !ct.IsCancellationRequested)
                {
                    client.Dispose();
                    client = null;
                    await verifyHostKey(presentedKeyType!, presentedFingerprint, ct).ConfigureAwait(false);
                    expectedFingerprint = presentedFingerprint;
                }
                catch (Exception) when (presentedFingerprint is not null && expectedFingerprint != presentedFingerprint && !ct.IsCancellationRequested)
                {
                    throw new HostKeyRejectedException(CoreText.Get(
                        $"The host key changed. Presented: {presentedFingerprint}; trusted: {expectedFingerprint}. Verify the server identity before proceeding.",
                        $"主机密钥已变更。当前指纹：{presentedFingerprint}；已信任指纹：{expectedFingerprint}。请核实服务器身份。"));
                }
            }
            throw new IOException(CoreText.Get("The SSH connection did not complete.", "SSH 连接未完成。"));
        }
        catch
        {
            client?.Dispose();
            authentication?.Dispose();
            key?.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Client.Dispose(); }
        finally
        {
            _authentication.Dispose();
            _key?.Dispose();
        }
    }
}
