using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;

namespace ServerSoftwareManager.Services;

/// <summary>
/// Alternative Anmeldedaten für diese Sitzung. Das Passwort liegt nur als SecureString im Speicher
/// und wird nie gespeichert oder geloggt.
/// </summary>
public sealed class SessionCredential : IDisposable
{
    public string UserName { get; }
    public SecureString Password { get; }

    public SessionCredential(string userName, SecureString password)
    {
        UserName = userName.Trim();
        Password = password.Copy();
        Password.MakeReadOnly();
    }

    /// <summary>Nur für APIs, die zwingend einen String brauchen (DirectoryEntry, stdin an powershell.exe).</summary>
    internal string PlainPassword()
    {
        var p = IntPtr.Zero;
        try
        {
            p = Marshal.SecureStringToGlobalAllocUnicode(Password);
            return Marshal.PtrToStringUni(p) ?? "";
        }
        finally
        {
            if (p != IntPtr.Zero) Marshal.ZeroFreeGlobalAllocUnicode(p);
        }
    }

    public void Dispose() => Password.Dispose();
}

/// <summary>
/// Baut eine SMB-Sitzung zu \\server\IPC$ mit den Sitzungs-Anmeldedaten auf (wie "net use").
/// Remote-Registry, ADMIN$-Kopie und PsExec nutzen diese Sitzung, ohne dass das Passwort auf der Kommandozeile steht.
/// Ohne Anmeldedaten passiert nichts (aktueller Benutzer).
/// </summary>
public sealed class NetConnection : IDisposable
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCE
    {
        public int dwScope;
        public int dwType;
        public int dwDisplayType;
        public int dwUsage;
        public string? lpLocalName;
        public string? lpRemoteName;
        public string? lpComment;
        public string? lpProvider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetAddConnection2W(ref NETRESOURCE netResource, IntPtr password, string? userName, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetCancelConnection2W(string name, int flags, bool force);

    private const int ErrorSessionCredentialConflict = 1219;
    private readonly string? _remote;

    private NetConnection(string? remote) => _remote = remote;

    public static NetConnection Open(string host, SessionCredential? cred)
    {
        if (cred == null) return new NetConnection(null);

        var remote = $@"\\{host}\IPC$";
        var nr = new NETRESOURCE { dwType = 0, lpRemoteName = remote };
        var pw = Marshal.SecureStringToGlobalAllocUnicode(cred.Password);
        try
        {
            var rc = WNetAddConnection2W(ref nr, pw, cred.UserName, 0);
            if (rc == ErrorSessionCredentialConflict)
                throw new InvalidOperationException(
                    $"Zu {host} besteht schon eine Verbindung mit anderen Anmeldedaten (1219). Trennen mit: net use \\\\{host}\\IPC$ /delete");
            if (rc != 0)
                throw new Win32Exception(rc, $"Anmeldung an \\\\{host}\\IPC$ fehlgeschlagen: {new Win32Exception(rc).Message} ({rc})");
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(pw);
        }
        return new NetConnection(remote);
    }

    public void Dispose()
    {
        if (_remote != null) WNetCancelConnection2W(_remote, 0, true);
    }
}
