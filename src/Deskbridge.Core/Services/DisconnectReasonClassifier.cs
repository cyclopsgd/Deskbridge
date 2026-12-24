namespace Deskbridge.Core.Services;

/// <summary>
/// Categorization of RDP disconnect-reason codes per RDP-ACTIVEX-PITFALLS §7. Used by
/// <see cref="DisconnectReasonClassifier.ShouldAutoRetry"/> to enforce the D-06 skip
/// list — authentication and licensing failures go straight to the manual overlay
/// (no backoff loop is meaningful for credential errors).
/// </summary>
public enum DisconnectCategory
{
    /// <summary>Code 2 — app-initiated disconnect. Never auto-retry.</summary>
    UserInitiated,
    /// <summary>Code 3 — server terminated the session. Retry with overlay.</summary>
    ServerInitiated,
    /// <summary>Codes 264, 516, 772, 1028, 2308 — transport failure. Retry with overlay.</summary>
    NetworkLost,
    /// <summary>Codes 260, 520 — name-resolution failure. Retry with overlay.</summary>
    DnsFailure,
    /// <summary>
    /// Codes 2055, 2567, 2823, 3335, 3591, 3847 — credential / policy failures.
    /// D-06: SKIP auto-retry, show manual overlay immediately.
    /// </summary>
    Authentication,
    /// <summary>Codes 2056, 2312 — licensing failures. D-06: SKIP auto-retry.</summary>
    Licensing,
    /// <summary>Code 3334 — protocol error. Retry with overlay (may be transient).</summary>
    Protocol,
    /// <summary>Code 1 -- user logged off from within the remote session. Close the tab.</summary>
    Logoff,
    /// <summary>Any code not in the documented table. Default retry behaviour.</summary>
    Unknown,

    // The categories below come from the extended reason. In all of them somebody or something
    // on the server ended the session on purpose, so reconnecting on our own would undo it.

    /// <summary>The account signed in from another computer and took the session over.</summary>
    ReplacedByOtherConnection,
    /// <summary>The session was disconnected on the server (an administrator, or Start > Disconnect).</summary>
    DisconnectedOnServer,
    /// <summary>The session was signed out by an administrator or a policy.</summary>
    SignedOutByServer,
    /// <summary>The server's idle limit was reached.</summary>
    IdleTimeout,
    /// <summary>The server's sign-in time limit was reached.</summary>
    LogonTimeout,
    /// <summary>The server refused this user or this connection.</summary>
    AccessDenied,
}

/// <summary>
/// Disconnect-reason classifier + describer. Protocol-agnostic per D-10 — the
/// <see cref="Describe"/> method takes a delegate so Core never references AxMSTSCLib.
///
/// <para>Plan 04-03 expands the Plan 04-02 stub with the full <see cref="DisconnectCategory"/>
/// enum, <see cref="Classify"/>, and <see cref="ShouldAutoRetry"/> (D-06 skip list).</para>
///
/// <para><b>Security:</b> the returned <see cref="Describe"/> string is safe to log —
/// it is sourced from the RDP ActiveX's <c>GetErrorDescription</c> (user-visible, no
/// credential content) or a generic fallback. Never contains password material.</para>
/// </summary>
public static class DisconnectReasonClassifier
{
    private static readonly HashSet<int> UserInitiatedCodes = [2];
    private static readonly HashSet<int> LogoffCodes = [1];
    private static readonly HashSet<int> ServerInitiatedCodes = [3];
    private static readonly HashSet<int> NetworkLostCodes = [264, 516, 772, 1028, 2308];
    private static readonly HashSet<int> DnsFailureCodes = [260, 520];
    private static readonly HashSet<int> AuthenticationCodes = [2055, 2567, 2823, 3335, 3591, 3847];
    private static readonly HashSet<int> LicensingCodes = [2056, 2312];
    private static readonly HashSet<int> ProtocolCodes = [3334];

    /// <summary>
    /// Maps a disconnect-reason code to its category. Codes not in the documented
    /// table fall through to <see cref="DisconnectCategory.Unknown"/>.
    /// </summary>
    public static DisconnectCategory Classify(int discReason) => discReason switch
    {
        _ when LogoffCodes.Contains(discReason) => DisconnectCategory.Logoff,
        _ when UserInitiatedCodes.Contains(discReason) => DisconnectCategory.UserInitiated,
        _ when ServerInitiatedCodes.Contains(discReason) => DisconnectCategory.ServerInitiated,
        _ when NetworkLostCodes.Contains(discReason) => DisconnectCategory.NetworkLost,
        _ when DnsFailureCodes.Contains(discReason) => DisconnectCategory.DnsFailure,
        _ when AuthenticationCodes.Contains(discReason) => DisconnectCategory.Authentication,
        _ when LicensingCodes.Contains(discReason) => DisconnectCategory.Licensing,
        _ when ProtocolCodes.Contains(discReason) => DisconnectCategory.Protocol,
        _ => DisconnectCategory.Unknown,
    };

    /// <summary>
    /// Classifies a disconnect using the extended reason as well. The basic reason 3 ("ended by
    /// the server") covers a reboot, where reconnecting helps, and a takeover from another
    /// computer, where reconnecting takes the session straight back from the person who just
    /// signed in. Only the extended reason tells them apart (RDP-ACTIVEX-PITFALLS §7).
    /// </summary>
    public static DisconnectCategory Classify(int discReason, int extendedReason) => extendedReason switch
    {
        1 or 11 => DisconnectCategory.DisconnectedOnServer,
        2 => DisconnectCategory.SignedOutByServer,
        3 => DisconnectCategory.IdleTimeout,
        4 => DisconnectCategory.LogonTimeout,
        5 => DisconnectCategory.ReplacedByOtherConnection,
        7 or 8 or 9 => DisconnectCategory.AccessDenied,
        10 => DisconnectCategory.Authentication,
        12 => DisconnectCategory.Logoff,
        >= 256 and <= 267 => DisconnectCategory.Licensing,
        _ => Classify(discReason),
    };

    /// <summary>
    /// One plain sentence for the reconnect overlay when we are not going to retry on our own.
    /// </summary>
    public static string ExplainToUser(DisconnectCategory category) => category switch
    {
        DisconnectCategory.ReplacedByOtherConnection => "This account signed in from another computer.",
        DisconnectCategory.DisconnectedOnServer => "The session was disconnected on the server.",
        DisconnectCategory.SignedOutByServer => "The session was signed out on the server.",
        DisconnectCategory.IdleTimeout => "The server closed the session because it was idle.",
        DisconnectCategory.LogonTimeout => "The server closed the session because signing in took too long.",
        DisconnectCategory.AccessDenied => "The server refused the connection.",
        DisconnectCategory.Authentication => "The server did not accept the sign-in details.",
        DisconnectCategory.Licensing => "The server has a Remote Desktop licensing problem.",
        _ => "The connection to the server was lost.",
    };

    /// <summary>
    /// Whether this logon "error" means that the password we sent did not sign the person in. The
    /// others are reported during a normal sign-in too: -2 is "the logon goes on", -3 to -7 are
    /// other screens of the server, and 3 is a notice such as a legal text.
    /// </summary>
    public static bool IsLoginRefused(int logonError) => logonError is not ((>= -7 and <= -2) or 3);

    /// <summary>
    /// D-06 skip gate. Returns <c>true</c> for categories whose transient failure
    /// can plausibly clear with a retry (network, DNS, server, protocol, unknown).
    /// Returns <c>false</c> for user-initiated, authentication, and licensing —
    /// those require user intervention so the manual overlay shows immediately.
    /// </summary>
    public static bool ShouldAutoRetry(DisconnectCategory cat) => cat is
        DisconnectCategory.ServerInitiated or
        DisconnectCategory.NetworkLost or
        DisconnectCategory.DnsFailure or
        DisconnectCategory.Protocol or
        DisconnectCategory.Unknown;

    /// <summary>
    /// Returns a safe human-readable string for a disconnect-reason / extended-reason pair.
    /// If <paramref name="getErrorDescription"/> is provided and returns a non-empty string,
    /// that wins; otherwise a generic fallback is returned. Never contains credential material.
    /// </summary>
    public static string Describe(int discReason, int extendedReason, Func<uint, uint, string>? getErrorDescription = null)
    {
        if (getErrorDescription is not null)
        {
            try
            {
                var desc = getErrorDescription((uint)discReason, (uint)extendedReason);
                if (!string.IsNullOrWhiteSpace(desc))
                {
                    return desc;
                }
            }
            catch
            {
                // COM call may throw mid-teardown. Fall through to fallback text.
            }
        }
        return $"Disconnect reason {discReason} (extended {extendedReason})";
    }
}
