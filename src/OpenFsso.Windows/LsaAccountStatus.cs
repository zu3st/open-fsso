using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using OpenFsso.Core;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Networking.ActiveDirectory;
using Windows.Win32.Security;
using Windows.Win32.Security.Authentication.Identity;

namespace OpenFsso.Windows;

// Asks the domain whether an account is still valid with a Kerberos S4U logon,
// as the receiver's computer account. The domain controller answers for
// disabled, expired and deleted accounts without any credentials of the user.
// A locked-out account keeps its mapping, as it keeps its Windows session:
// anyone can lock an account out with wrong passwords.
// The token is closed at once and never used.
// The name goes as name@DOMAIN in one string. With the DNS name of the domain it
// could be the UPN of another account, and with a separate realm LSA answers
// later requests from its ticket cache instead of asking the domain controller.
public sealed unsafe class LsaAccountStatus : IDisposable
{
    private const uint StatusAccountRestriction = 0xC000006E, StatusLogonFailure = 0xC000006D, StatusNoSuchUser = 0xC0000064;
    private const uint StatusAccountDisabled = 0xC0000072, StatusAccountExpired = 0xC0000193;
    private const string NoAccount = "";
    // A check that has waited this long means the domain is not answering.
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(1);
    // Start of the oldest check in flight, 0 when none.
    private long oldest;
    private HANDLE lsa;
    private readonly uint package;

    public LsaAccountStatus()
    {
        HANDLE handle;
        Check(PInvoke.LsaConnectUntrusted(&handle));
        lsa = handle;
        fixed (byte* name = "Kerberos\0"u8)
        {
            var kerberos = new LSA_STRING { Length = 8, MaximumLength = 9, Buffer = new PSTR(name) };
            uint id;
            Check(PInvoke.LsaLookupAuthenticationPackage(lsa, &kerberos, &id));
            package = id;
        }
    }

    public AccountCheck Check(AuthenticatedUser user)
    {
        long running = Interlocked.CompareExchange(ref oldest, Stopwatch.GetTimestamp(), 0);
        // While one check hangs on an unreachable domain, later ones do not queue behind it.
        if (running != 0 && Stopwatch.GetElapsedTime(running) > Slow)
        {
            return new(AccountState.Unknown, "domain-not-answering");
        }

        try
        {
            return Decide(user, Ask, CurrentName);
        }
        finally
        {
            if (running == 0)
            {
                Volatile.Write(ref oldest, 0);
            }
        }
    }

    // The domain's answer to a name, as NTSTATUS codes.
    public readonly record struct Answer(uint Status, uint Sub)
    {
        public uint Code => Status == StatusAccountRestriction ? Sub : Status;
        public override string ToString() => $"0x{Status:X8}/0x{Sub:X8}";
    }

    // The user's name comes from a ticket that may be hours old. The account may
    // have been renamed or deleted since, and the name may belong to another one
    // now, so the name the SID has now decides. The SID in the logon's token cannot
    // tell: LSA may take it from its ticket cache.
    public static AccountCheck Decide(AuthenticatedUser user, Func<string, Answer> ask, Func<AuthenticatedUser, string?> currentName)
    {
        if (user.Name.IndexOf('\\') <= 0)
        {
            return new(AccountState.Unknown, "name-without-domain");
        }

        var answer = ask(user.Name);
        // Without an answer from the domain, a lookup would only wait for it again.
        if (answer.Code is 0 or StatusLogonFailure or StatusNoSuchUser or StatusAccountDisabled or StatusAccountExpired)
        {
            string? name = currentName(user);
            if (name == NoAccount)
            {
                return new(AccountState.Revoked, "account-not-found");
            }

            if (name != null && !name.Equals(user.Name, StringComparison.OrdinalIgnoreCase))
            {
                answer = ask(name);
            }
        }

        var state = answer.Code switch
        {
            0 => AccountState.Valid,
            StatusAccountDisabled or StatusAccountExpired => AccountState.Revoked,
            _ => AccountState.Unknown
        };
        return new(state, answer.ToString());
    }

    // account is DOMAIN\name, as HTTP.sys and LookupAccountSid give it.
    private Answer Ask(string account)
    {
        int slash = account.IndexOf('\\');
        byte[] name = Encoding.Unicode.GetBytes(account[(slash + 1)..] + "@" + account[..slash]);
        // LSA requires the strings inside the submitted buffer.
        int header = sizeof(KERB_S4U_LOGON);
        byte* buffer = (byte*)NativeMemory.AllocZeroed((nuint)(header + name.Length));
        try
        {
            name.CopyTo(new Span<byte>(buffer + header, name.Length));
            *(KERB_S4U_LOGON*)buffer = new KERB_S4U_LOGON
            {
                MessageType = KERB_LOGON_SUBMIT_TYPE.KerbS4ULogon,
                Flags = 0,
                ClientUpn = new LSA_UNICODE_STRING { Length = (ushort)name.Length, MaximumLength = (ushort)name.Length, Buffer = new PWSTR((char*)(buffer + header)) },
                ClientRealm = default
            };
            var source = new TOKEN_SOURCE();
            "OpenFsso"u8.CopyTo(new Span<byte>(&source.SourceName, 8));
            NTSTATUS status;
            int sub;
            void* profile;
            uint profileLength;
            LUID logonId;
            HANDLE token;
            QUOTA_LIMITS quotas;
            fixed (byte* origin = "OpenFsso\0"u8)
            {
                var originName = new LSA_STRING { Length = 8, MaximumLength = 9, Buffer = new PSTR(origin) };
                status = PInvoke.LsaLogonUser(lsa, &originName, SECURITY_LOGON_TYPE.Network, package, buffer, (uint)(header + name.Length), null, &source, &profile, &profileLength, &logonId, &token, &quotas, &sub);
            }

            if (profile != null)
            {
                PInvoke.LsaFreeReturnBuffer(profile);
            }

            if (status == 0 && token != default)
            {
                PInvoke.CloseHandle(token);
            }

            return new((uint)status.Value, (uint)sub);
        }
        finally
        {
            NativeMemory.Free(buffer);
        }
    }

    // The account's name now, NoAccount when it is gone, null when the lookup fails.
    // It asks a domain controller, as the local lookup may answer from its cache.
    private static string? CurrentName(AuthenticatedUser user)
    {
        DOMAIN_CONTROLLER_INFOW* info;
        if (PInvoke.DsGetDcName(null, user.Name[..user.Name.IndexOf('\\')], null, null, PInvoke.DS_RETURN_DNS_NAME, out info) != 0)
        {
            return null;
        }

        try
        {
            var account = new SecurityIdentifier(user.Sid);
            byte[] sid = new byte[account.BinaryLength];
            account.GetBinaryForm(sid, 0);
            const int Capacity = 256;
            char* name = stackalloc char[Capacity], domain = stackalloc char[Capacity];
            uint nameLength = Capacity, domainLength = Capacity;
            SID_NAME_USE use;
            fixed (byte* pointer = sid)
            {
                if (PInvoke.LookupAccountSid(info->DomainControllerName, new PSID(pointer), name, &nameLength, domain, &domainLength, &use))
                {
                    return $"{new string(domain)}\\{new string(name)}";
                }
            }

            return Marshal.GetLastPInvokeError() == (int)WIN32_ERROR.ERROR_NONE_MAPPED ? NoAccount : null;
        }
        finally
        {
            PInvoke.NetApiBufferFree(info);
        }
    }

    private static void Check(NTSTATUS status)
    {
        if (status != 0)
        {
            throw new System.ComponentModel.Win32Exception((int)PInvoke.LsaNtStatusToWinError(status), "LSA connection for account status checks failed.");
        }
    }

    public void Dispose()
    {
        if (lsa != default)
        {
            PInvoke.LsaDeregisterLogonProcess(lsa);
            lsa = default;
        }
    }
}
