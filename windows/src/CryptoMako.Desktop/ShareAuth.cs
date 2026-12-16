using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Security.Credentials.UI;
using WinRT;

namespace CryptoMako.Desktop;

/// <summary>
/// Identity check before "Share vault…" shows secrets: Windows Hello (PIN, fingerprint or face) when it is set
/// up, otherwise the Windows account password (Windows credential prompt, verified against this PC or its
/// domain). Anything other than success means no window.
/// </summary>
internal static class ShareAuth
{
    internal enum Outcome { Verified, Cancelled, Failed }

    internal sealed record Result(Outcome Outcome, string Method, string? Message);

    [ComImport]
    [Guid("39E050C3-4E74-441A-8DC0-B81104DF949C")]
    [InterfaceType(ComInterfaceType.InterfaceIsIInspectable)]
    private interface IUserConsentVerifierInterop
    {
        IAsyncOperation<UserConsentVerificationResult> RequestVerificationForWindowAsync(IntPtr appWindow, [MarshalAs(UnmanagedType.HString)] string message);
    }

    internal static async Task<Result> VerifyAsync(IntPtr owner, string vaultName)
    {
        var reason = $"Confirm it's you to share the vault \"{vaultName}\" and show its passwords.";
        UserConsentVerifierAvailability availability;
        try { availability = await UserConsentVerifier.CheckAvailabilityAsync(); }
        catch { availability = UserConsentVerifierAvailability.NotConfiguredForUser; }

        if (availability == UserConsentVerifierAvailability.Available)
        {
            try
            {
                var interop = ActivationFactory.Get("Windows.Security.Credentials.UI.UserConsentVerifier").AsInterface<IUserConsentVerifierInterop>();
                var result = await interop.RequestVerificationForWindowAsync(owner, reason);
                return result switch
                {
                    UserConsentVerificationResult.Verified => new Result(Outcome.Verified, "Windows Hello", null),
                    UserConsentVerificationResult.Canceled => new Result(Outcome.Cancelled, "Windows Hello", null),
                    UserConsentVerificationResult.RetriesExhausted => new Result(Outcome.Failed, "Windows Hello", "Too many failed attempts. The vault was not shared."),
                    // Hello became unusable between the check and the prompt: fall back to the account password.
                    UserConsentVerificationResult.DeviceNotPresent or UserConsentVerificationResult.NotConfiguredForUser
                        or UserConsentVerificationResult.DisabledByPolicy => VerifyAccountPassword(owner, reason),
                    _ => new Result(Outcome.Failed, "Windows Hello", "Windows Hello couldn't confirm it's you. The vault was not shared."),
                };
            }
            catch (Exception ex)
            {
                return new Result(Outcome.Failed, "Windows Hello", "Windows Hello couldn't be shown: " + ex.Message);
            }
        }
        return VerifyAccountPassword(owner, reason);
    }

    // ---- Windows account password fallback ------------------------------------------------

    private const int CREDUIWIN_GENERIC = 0x1;
    private const int CREDUIWIN_ENUMERATE_CURRENT_USER = 0x200;
    private const int ERROR_CANCELLED = 1223;
    private const int LOGON32_LOGON_NETWORK = 3;
    private const int LOGON32_PROVIDER_DEFAULT = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDUI_INFO
    {
        public int cbSize;
        public IntPtr hwndParent;
        public string? pszMessageText;
        public string? pszCaptionText;
        public IntPtr hbmBanner;
    }

    [DllImport("credui.dll", CharSet = CharSet.Unicode)]
    private static extern int CredUIPromptForWindowsCredentials(ref CREDUI_INFO uiInfo, int authError, ref uint authPackage,
        IntPtr inAuthBuffer, uint inAuthBufferSize, out IntPtr outAuthBuffer, out uint outAuthBufferSize, ref bool save, int flags);

    [DllImport("credui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredUnPackAuthenticationBuffer(int flags, IntPtr authBuffer, uint authBufferSize,
        IntPtr userName, ref int userNameSize, IntPtr domain, ref int domainSize, IntPtr password, ref int passwordSize);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LogonUser(string user, string? domain, IntPtr password, int logonType, int provider, out IntPtr token);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("secur32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserNameEx(int nameFormat, System.Text.StringBuilder name, ref int size);

    private static Result VerifyAccountPassword(IntPtr owner, string reason)
    {
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var info = new CREDUI_INFO
            {
                cbSize = Marshal.SizeOf<CREDUI_INFO>(),
                hwndParent = owner,
                pszCaptionText = "CryptoMako — Share vault",
                pszMessageText = reason + " Enter your Windows password.",
            };
            uint package = 0;
            var save = false;
            var rc = CredUIPromptForWindowsCredentials(ref info, attempt == 1 ? 0 : 1326 /* ERROR_LOGON_FAILURE */, ref package,
                IntPtr.Zero, 0, out var buffer, out var size, ref save, CREDUIWIN_GENERIC | CREDUIWIN_ENUMERATE_CURRENT_USER);
            if (rc == ERROR_CANCELLED) return new Result(Outcome.Cancelled, "Windows password", null);
            if (rc != 0 || buffer == IntPtr.Zero) return new Result(Outcome.Failed, "Windows password", "The Windows password prompt couldn't be shown. The vault was not shared.");

            string user = "", domain = "";
            var password = IntPtr.Zero;
            var passwordChars = 0;
            bool ok;
            try
            {
                int userLen = 0, domainLen = 0, passLen = 0;
                CredUnPackAuthenticationBuffer(0, buffer, size, IntPtr.Zero, ref userLen, IntPtr.Zero, ref domainLen, IntPtr.Zero, ref passLen);
                var userBuf = Marshal.AllocHGlobal(Math.Max(userLen, 1) * 2);
                var domainBuf = Marshal.AllocHGlobal(Math.Max(domainLen, 1) * 2);
                passwordChars = Math.Max(passLen, 1);
                password = Marshal.AllocHGlobal(passwordChars * 2);
                try
                {
                    ok = CredUnPackAuthenticationBuffer(0, buffer, size, userBuf, ref userLen, domainBuf, ref domainLen, password, ref passLen);
                    if (ok)
                    {
                        user = Marshal.PtrToStringUni(userBuf) ?? "";
                        domain = Marshal.PtrToStringUni(domainBuf) ?? "";
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(userBuf);
                    Marshal.FreeHGlobal(domainBuf);
                }
            }
            finally
            {
                // Wipe the marshalled copy of the credential blob.
                for (var i = 0; i < size; i++) Marshal.WriteByte(buffer, i, 0);
                Marshal.FreeCoTaskMem(buffer);
            }

            var verified = false;
            try
            {
                if (ok) verified = CheckPassword(user, domain, password);
            }
            finally
            {
                if (password != IntPtr.Zero)
                {
                    for (var i = 0; i < passwordChars * 2; i++) Marshal.WriteByte(password, i, 0);
                    Marshal.FreeHGlobal(password);
                }
            }
            if (verified) return new Result(Outcome.Verified, "Windows password", null);
        }
        return new Result(Outcome.Failed, "Windows password", "The Windows password wasn't correct. The vault was not shared.");
    }

    /// <summary>Only the signed-in Windows user may pass: another account's password is refused.</summary>
    private static bool CheckPassword(string user, string domain, IntPtr password)
    {
        if (string.IsNullOrEmpty(user)) return false;
        var name = user;
        var dom = domain;
        var slash = user.IndexOf('\\');
        if (slash > 0) { dom = user[..slash]; name = user[(slash + 1)..]; }
        var at = name.IndexOf('@');
        if (at > 0 && string.IsNullOrEmpty(dom)) { dom = name[(at + 1)..]; name = name[..at]; }

        if (!IsCurrentUser(user, name, dom)) return false;

        // An empty password never passes (accounts without a password can't protect the secrets).
        if (password == IntPtr.Zero || string.IsNullOrEmpty(Marshal.PtrToStringUni(password))) return false;

        if (LogonUser(name, string.IsNullOrEmpty(dom) ? "." : dom, password, LOGON32_LOGON_NETWORK, LOGON32_PROVIDER_DEFAULT, out var token))
        {
            CloseHandle(token);
            return true;
        }
        return false;
    }

    private static bool IsCurrentUser(string typed, string name, string domain)
    {
        var current = Environment.UserName;
        if (string.Equals(name, current, StringComparison.OrdinalIgnoreCase)) return true;
        // Microsoft accounts: the prompt may return the e-mail address; compare with the UPN when available.
        try
        {
            var size = 0;
            GetUserNameEx(8 /* NameUserPrincipal */, new System.Text.StringBuilder(0), ref size);
            if (size > 0)
            {
                var sb = new System.Text.StringBuilder(size);
                if (GetUserNameEx(8, sb, ref size) && string.Equals(typed, sb.ToString(), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { /* not available */ }
        return false;
    }
}
