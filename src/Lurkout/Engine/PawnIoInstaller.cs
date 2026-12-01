using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;

namespace Lurkout.Engine;

enum PawnIoOutcome { Installed, NeedsRestartOfWindows, Cancelled, Failed }

/// <summary>
/// Installs PawnIO, the signed driver that lets Lurkout read CPU temperature, when the person
/// presses Install on the Setup card. PawnIO's terms don't allow other apps to ship its installer,
/// so it is downloaded at that moment from the link PawnIO's own site uses, run only if Windows
/// confirms it is signed by PawnIO's author, and shown with its own window so the person sees
/// what is being installed. This is the only time Lurkout goes on the internet.
/// </summary>
static class PawnIoInstaller
{
    /// <summary>The "Download now" link on pawnio.eu: always the latest official release.</summary>
    public const string DownloadUrl = "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";

    const long MaxBytes = 32 * 1024 * 1024;
    static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lurkout", "downloads");

    public static (PawnIoOutcome Outcome, string Message) Install(Action<string> progress)
    {
        string file;
        progress("Downloading PawnIO from its official page…");
        try { file = Download(); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Log.Write("pawnio", $"download failed: {e.GetType().Name}: {e.Message}");
            return (PawnIoOutcome.Failed, "Couldn't download PawnIO. Check the internet connection, or get it from pawnio.eu.");
        }

        try
        {
            // Held open (others may read, not change) from the check until the installer has
            // started, so the file that runs is the file that was checked.
            using var hold = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            var (signed, signer) = Verify(file);
            Log.Write("pawnio", $"downloaded {new FileInfo(file).Length / 1024} KB, version {FileVersionInfo.GetVersionInfo(file).FileVersion}, signature: {signer}");
            if (!signed)
                return (PawnIoOutcome.Failed, "The download isn't signed by PawnIO's author, so Lurkout didn't run it. Get PawnIO from pawnio.eu instead.");

            progress("Waiting for PawnIO's installer. Windows will ask for permission first.");
            Process? setup;
            try
            {
                setup = Process.Start(new ProcessStartInfo(file) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Folder });
            }
            catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223)   // ERROR_CANCELLED
            {
                return (PawnIoOutcome.Cancelled, "Windows did not get permission, so PawnIO was not installed.");
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                Log.Write("pawnio", $"could not start the installer: {e.Message}");
                return (PawnIoOutcome.Failed, "PawnIO's installer did not start. Get PawnIO from pawnio.eu instead.");
            }
            hold.Dispose();
            if (setup is null) return (PawnIoOutcome.Failed, "PawnIO's installer did not start.");
            using (setup)
            {
                setup.WaitForExit((int)TimeSpan.FromMinutes(15).TotalMilliseconds);
                int code = setup.HasExited ? setup.ExitCode : -1;
                Log.Write("pawnio", $"installer exit code {code}");
                if (Installed())
                    return code == 3010
                        ? (PawnIoOutcome.NeedsRestartOfWindows, "PawnIO is installed. Windows needs a restart before it works.")
                        : (PawnIoOutcome.Installed, "PawnIO is installed.");
                return (PawnIoOutcome.Cancelled, "PawnIO was not installed (its installer was closed or said no).");
            }
        }
        finally
        {
            try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Whether PawnIO's driver is registered with Windows.</summary>
    public static bool Installed()
    {
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
        return key is not null;
    }

    /// <summary>Downloads the installer into Lurkout's data folder and returns where it is.</summary>
    public static string Download()
    {
        Directory.CreateDirectory(Folder);
        var file = Path.Combine(Folder, "PawnIO_setup.exe");
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Lurkout");
        using var response = http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead).GetAwaiter().GetResult();
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("the download was not over HTTPS");
        if (response.Content.Headers.ContentLength > MaxBytes) throw new InvalidDataException("the download is far larger than PawnIO's installer");

        using var source = response.Content.ReadAsStream();
        using var target = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
        var buffer = new byte[81920];
        long total = 0;
        for (int read; (read = source.Read(buffer)) > 0;)
        {
            total += read;
            if (total > MaxBytes) throw new InvalidDataException("the download is far larger than PawnIO's installer");
            target.Write(buffer, 0, read);
        }
        return file;
    }

    /// <summary>
    /// True only when Windows finds the file's signature intact and trusted (chain and revocation
    /// checked) and the signer is PawnIO's author: CN=namazso.eu, O=namazso.
    /// </summary>
    public static (bool Signed, string Signer) Verify(string file)
    {
        int trust = WinVerifyTrust(file);
        if (trust != 0) return (false, $"not trusted by Windows (0x{trust:X8})");
        X509Certificate2 certificate;
        try
        {
#pragma warning disable SYSLIB0057   // reading the signer of a signed file, not loading a certificate file
            certificate = new X509Certificate2(X509Certificate.CreateFromSignedFile(file));
#pragma warning restore SYSLIB0057
        }
        catch (System.Security.Cryptography.CryptographicException) { return (false, "no signer found"); }
        using (certificate)
        {
            string subject = certificate.Subject;
            bool author = certificate.GetNameInfo(X509NameType.SimpleName, false) == "namazso.eu"
                          && Regex.IsMatch(subject, @"(^|,\s*)O=namazso(\s*,|$)");
            return (author, subject);
        }
    }

    // ------------------------------------------------------------------ Windows' signature check

    static int WinVerifyTrust(string file)
    {
        var fileInfo = new WinTrustFileInfo { cbStruct = Marshal.SizeOf<WinTrustFileInfo>(), pcwszFilePath = file };
        IntPtr filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(fileInfo, filePtr, false);
            var data = new WinTrustData
            {
                cbStruct = Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2,                 // WTD_UI_NONE
                fdwRevocationChecks = 1,        // WTD_REVOKE_WHOLECHAIN
                dwUnionChoice = 1,              // WTD_CHOICE_FILE
                pFile = filePtr,
                dwStateAction = 1,              // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x80,             // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
            };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");   // WINTRUST_ACTION_GENERIC_VERIFY_V2
            int result = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            data.dwStateAction = 2;             // WTD_STATEACTION_CLOSE
            WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            return result;
        }
        finally
        {
            Marshal.DestroyStructure<WinTrustFileInfo>(filePtr);
            Marshal.FreeHGlobal(filePtr);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WinTrustFileInfo
    {
        public int cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct WinTrustData
    {
        public int cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public int dwUIChoice;
        public int fdwRevocationChecks;
        public int dwUnionChoice;
        public IntPtr pFile;
        public int dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public int dwProvFlags;
        public int dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref WinTrustData data);
}
