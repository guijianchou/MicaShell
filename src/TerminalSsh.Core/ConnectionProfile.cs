using System.Text.RegularExpressions;

namespace TerminalSsh.Core;

public enum AuthenticationKind { Password, PrivateKey }
public enum SessionState { Disconnected, Connecting, Connected, Reconnecting, Faulted }
public enum HostKeyDecision { Reject, TrustOnce, TrustAndSave }

public sealed record Credentials(string Password, string KeyPassphrase, string PrivateKeyContent = "")
{
    public override string ToString() => "Credentials { [redacted] }";
}

public sealed record HostKeyChallenge(string Host, int Port, string KeyType, string Fingerprint,
    string? PreviouslyTrustedFingerprint);

public sealed class ConnectionProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string Username { get; set; } = "";
    public string Group { get; set; } = CoreText.Get("General", "默认分组");
    public AuthenticationKind Authentication { get; set; }
    public string PrivateKeyPath { get; set; } = "";
    public bool HasVaultPrivateKey { get; set; }
    public bool HasSavedCredential { get; set; }
    // Existing workspaces start at zero. Edits and clears invalidate saves from older connections.
    public long CredentialRevision { get; set; }
    public int KeepAliveSeconds { get; set; } = 20;
    public bool AutoReconnect { get; set; } = true;
    public int ReconnectAttempts { get; set; } = 5;
    public bool UseTmux { get; set; }
    public string TmuxSession { get; set; } = "main";

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Id)) return CoreText.Get("A connection ID is required.", "连接标识不能为空。");
        if (string.IsNullOrWhiteSpace(Name)) return CoreText.Get("Enter a connection name.", "请填写连接名称。");
        if (string.IsNullOrWhiteSpace(Host) || Host.Any(char.IsWhiteSpace) || Host.Contains('/') || Host.Contains('\\'))
            return CoreText.Get("Enter a hostname or IP address without a protocol, path or spaces.", "请填写主机名或 IP 地址（不含协议、路径或空格）。");
        if (Port is < 1 or > 65535) return CoreText.Get("The port must be between 1 and 65535.", "端口必须在 1–65535 之间。");
        if (string.IsNullOrWhiteSpace(Username) || Username.Any(char.IsControl)) return CoreText.Get("Enter a valid username.", "请填写有效的用户名。");
        if (!Enum.IsDefined(Authentication)) return CoreText.Get("This authentication method is not supported.", "不支持此身份验证方式。");
        if (Authentication == AuthenticationKind.PrivateKey && !HasVaultPrivateKey && string.IsNullOrWhiteSpace(PrivateKeyPath))
            return CoreText.Get("Choose a private key file or import one into the encrypted vault.", "请选择私钥文件或导入私钥到加密保险库。");
        if (KeepAliveSeconds is < 5 or > 300) return CoreText.Get("The keepalive interval must be between 5 and 300 seconds.", "保活间隔必须在 5–300 秒之间。");
        if (ReconnectAttempts is < 0 or > 20) return CoreText.Get("The retry limit must be between 0 and 20.", "重试次数必须在 0–20 之间。");
        if (UseTmux && !Regex.IsMatch(TmuxSession ?? "", "^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant))
            return CoreText.Get("Use 1–64 letters, digits, underscores or hyphens for the tmux session name.", "tmux 会话名仅支持 1–64 个字母、数字、下划线或连字符。");
        return null;
    }

    public ConnectionProfile Clone() => (ConnectionProfile)MemberwiseClone();
}
