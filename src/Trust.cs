using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Glance
{
    /// <summary>
    /// Answers "who made this program, and has it been changed since?" for the info card, using the same
    /// Authenticode check Windows itself uses. Read-only, offline (revocation is not fetched), never shows UI.
    /// Covers both signatures embedded in the file and the Windows catalogs that sign most system files.
    /// </summary>
    static class Trust
    {
        /// <summary>Files where a signature means something to the person deciding whether to run them.</summary>
        public static readonly HashSet<string> SignableExts = new HashSet<string>(
            "exe dll sys msi msp msix msixbundle appx appxbundle cab ocx cpl scr drv efi com".Split(' '), StringComparer.OrdinalIgnoreCase);

        /// <summary>Hashing a huge installer would keep a loader thread busy long after the preview closed.</summary>
        const long MaxCheckBytes = 1L << 30;

        static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        const uint WTD_UI_NONE = 2, WTD_REVOKE_NONE = 0, WTD_CHOICE_FILE = 1, WTD_CHOICE_CATALOG = 2;
        const uint WTD_STATEACTION_IGNORE = 0;
        const uint WTD_REVOCATION_CHECK_NONE = 0x10, WTD_CACHE_ONLY_URL_RETRIEVAL = 0x1000;

        const int TRUST_E_NOSIGNATURE = unchecked((int)0x800B0100);
        const int TRUST_E_SUBJECT_FORM_UNKNOWN = unchecked((int)0x800B0003);
        const int TRUST_E_PROVIDER_UNKNOWN = unchecked((int)0x800B0001);
        const int TRUST_E_BAD_DIGEST = unchecked((int)0x80096010);
        const int CERT_E_EXPIRED = unchecked((int)0x800B0101);
        const int CERT_E_REVOKED = unchecked((int)0x800B010C);
        const int CERT_E_UNTRUSTEDROOT = unchecked((int)0x800B0109);
        const int CERT_E_CHAINING = unchecked((int)0x800B010A);
        const int TRUST_E_EXPLICIT_DISTRUST = unchecked((int)0x800B0111);
        const int CRYPT_E_SECURITY_SETTINGS = unchecked((int)0x80092026);

        [StructLayout(LayoutKind.Sequential)]
        struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            public IntPtr pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct WINTRUST_CATALOG_INFO
        {
            public uint cbStruct;
            public uint dwCatalogVersion;
            public IntPtr pcwszCatalogFilePath;
            public IntPtr pcwszMemberTag;
            public IntPtr pcwszMemberFilePath;
            public IntPtr hMemberFile;
            public IntPtr pbCalculatedFileHash;
            public uint cbCalculatedFileHash;
            public IntPtr pcCatalogContext;
            public IntPtr hCatAdmin;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct WINTRUST_DATA
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pInfo;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct CATALOG_INFO
        {
            public uint cbStruct;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string wszCatalogFile;
        }

        [DllImport("wintrust.dll")]
        static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);

        [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool CryptCATAdminAcquireContext2(out IntPtr hCatAdmin, IntPtr pgSubsystem, string hashAlgorithm, IntPtr strongHashPolicy, uint flags);

        [DllImport("wintrust.dll", SetLastError = true)]
        static extern bool CryptCATAdminCalcHashFromFileHandle2(IntPtr hCatAdmin, SafeFileHandle hFile, ref uint cbHash, [Out] byte[] pbHash, uint flags);

        [DllImport("wintrust.dll", SetLastError = true)]
        static extern IntPtr CryptCATAdminEnumCatalogFromHash(IntPtr hCatAdmin, byte[] pbHash, uint cbHash, uint flags, IntPtr phPrevCatInfo);

        [DllImport("wintrust.dll", SetLastError = true)]
        static extern bool CryptCATCatalogInfoFromContext(IntPtr hCatInfo, ref CATALOG_INFO info, uint flags);

        [DllImport("wintrust.dll")]
        static extern bool CryptCATAdminReleaseCatalogContext(IntPtr hCatAdmin, IntPtr hCatInfo, uint flags);

        [DllImport("wintrust.dll")]
        static extern bool CryptCATAdminReleaseContext(IntPtr hCatAdmin, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

        /// <summary>A one-line verdict for the info card.</summary>
        public static string Describe(string path, long size)
        {
            if (size > MaxCheckBytes) return "Not checked (larger than 1 GB)";

            int hr = VerifyEmbedded(path);
            if (hr == TRUST_E_NOSIGNATURE || hr == TRUST_E_SUBJECT_FORM_UNKNOWN || hr == TRUST_E_PROVIDER_UNKNOWN)
            {
                string catalog;
                int chr = VerifyCatalog(path, out catalog);
                if (catalog == null) return "Not signed";
                return Verdict(chr, SignerOf(catalog), true);
            }
            return Verdict(hr, SignerOf(path), false);
        }

        static string Verdict(int hr, string signer, bool catalog)
        {
            string who = string.IsNullOrEmpty(signer) ? (catalog ? "a Windows catalog" : "an unnamed publisher") : signer;
            if (hr == 0) return "Signed by " + who + "  ·  verified";
            if (hr == TRUST_E_BAD_DIGEST) return "Signed by " + who + ", but the file was changed after signing";
            if (hr == CERT_E_REVOKED) return "Signed by " + who + ", but the certificate was revoked";
            if (hr == TRUST_E_EXPLICIT_DISTRUST) return "Signed by " + who + ", but that certificate is blocked on this PC";
            if (hr == CERT_E_EXPIRED) return "Signed by " + who + ", but the certificate has expired";
            if (hr == CERT_E_UNTRUSTEDROOT || hr == CERT_E_CHAINING) return "Signed by " + who + ", but not by a trusted authority";
            if (hr == CRYPT_E_SECURITY_SETTINGS) return "Signed by " + who + ", but blocked by this PC's security settings";
            return "Signed by " + who + ", but the signature is not valid";
        }

        static int VerifyEmbedded(string path)
        {
            IntPtr pPath = Marshal.StringToHGlobalUni(path);
            IntPtr pInfo = IntPtr.Zero;
            try
            {
                WINTRUST_FILE_INFO fi = new WINTRUST_FILE_INFO();
                fi.cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_FILE_INFO));
                fi.pcwszFilePath = pPath;
                pInfo = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WINTRUST_FILE_INFO)));
                Marshal.StructureToPtr(fi, pInfo, false);
                return Verify(WTD_CHOICE_FILE, pInfo);
            }
            finally
            {
                if (pInfo != IntPtr.Zero) Marshal.FreeHGlobal(pInfo);
                Marshal.FreeHGlobal(pPath);
            }
        }

        static int Verify(uint choice, IntPtr pInfo)
        {
            WINTRUST_DATA d = new WINTRUST_DATA();
            d.cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_DATA));
            d.dwUIChoice = WTD_UI_NONE;
            d.fdwRevocationChecks = WTD_REVOKE_NONE;
            d.dwUnionChoice = choice;
            d.pInfo = pInfo;
            d.dwStateAction = WTD_STATEACTION_IGNORE;
            d.dwProvFlags = WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL;   // never goes to the network
            Guid action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
            return WinVerifyTrust(new IntPtr(-1), ref action, ref d);   // INVALID_HANDLE_VALUE: no UI, ever
        }

        /// <summary>Most of Windows is signed through catalogs rather than in the file. SHA-256 catalogs first, then legacy SHA-1.</summary>
        static int VerifyCatalog(string path, out string catalog)
        {
            catalog = null;
            int hr = TRUST_E_NOSIGNATURE;
            foreach (string alg in new[] { "SHA256", null })
            {
                hr = VerifyCatalog(path, alg, out catalog);
                if (catalog != null) return hr;
            }
            return hr;
        }

        static int VerifyCatalog(string path, string alg, out string catalog)
        {
            catalog = null;
            IntPtr admin;
            if (!CryptCATAdminAcquireContext2(out admin, IntPtr.Zero, alg, IntPtr.Zero, 0)) return TRUST_E_NOSIGNATURE;
            IntPtr catInfo = IntPtr.Zero;
            try
            {
                byte[] hash;
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    uint cb = 0;
                    CryptCATAdminCalcHashFromFileHandle2(admin, fs.SafeFileHandle, ref cb, null, 0);
                    if (cb == 0 || cb > 256) return TRUST_E_NOSIGNATURE;
                    hash = new byte[cb];
                    if (!CryptCATAdminCalcHashFromFileHandle2(admin, fs.SafeFileHandle, ref cb, hash, 0)) return TRUST_E_NOSIGNATURE;
                }

                catInfo = CryptCATAdminEnumCatalogFromHash(admin, hash, (uint)hash.Length, 0, IntPtr.Zero);
                if (catInfo == IntPtr.Zero) return TRUST_E_NOSIGNATURE;
                CATALOG_INFO ci = new CATALOG_INFO();
                ci.cbStruct = (uint)Marshal.SizeOf(typeof(CATALOG_INFO));
                if (!CryptCATCatalogInfoFromContext(catInfo, ref ci, 0) || string.IsNullOrEmpty(ci.wszCatalogFile)) return TRUST_E_NOSIGNATURE;
                catalog = ci.wszCatalogFile;

                StringBuilder tag = new StringBuilder(hash.Length * 2);
                foreach (byte b in hash) tag.Append(b.ToString("X2"));

                IntPtr pCat = Marshal.StringToHGlobalUni(catalog);
                IntPtr pTag = Marshal.StringToHGlobalUni(tag.ToString());
                IntPtr pPath = Marshal.StringToHGlobalUni(path);
                GCHandle pin = GCHandle.Alloc(hash, GCHandleType.Pinned);
                IntPtr pInfo = IntPtr.Zero;
                try
                {
                    WINTRUST_CATALOG_INFO wci = new WINTRUST_CATALOG_INFO();
                    wci.cbStruct = (uint)Marshal.SizeOf(typeof(WINTRUST_CATALOG_INFO));
                    wci.pcwszCatalogFilePath = pCat;
                    wci.pcwszMemberTag = pTag;
                    wci.pcwszMemberFilePath = pPath;
                    wci.pbCalculatedFileHash = pin.AddrOfPinnedObject();
                    wci.cbCalculatedFileHash = (uint)hash.Length;
                    wci.hCatAdmin = admin;
                    pInfo = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(WINTRUST_CATALOG_INFO)));
                    Marshal.StructureToPtr(wci, pInfo, false);
                    return Verify(WTD_CHOICE_CATALOG, pInfo);
                }
                finally
                {
                    if (pInfo != IntPtr.Zero) Marshal.FreeHGlobal(pInfo);
                    pin.Free();
                    Marshal.FreeHGlobal(pPath);
                    Marshal.FreeHGlobal(pTag);
                    Marshal.FreeHGlobal(pCat);
                }
            }
            finally
            {
                if (catInfo != IntPtr.Zero) CryptCATAdminReleaseCatalogContext(admin, catInfo, 0);
                CryptCATAdminReleaseContext(admin, 0);
            }
        }

        /// <summary>The signer's display name, e.g. "Microsoft Corporation". Works for signed files and for catalogs.</summary>
        static string SignerOf(string path)
        {
            try
            {
                X509Certificate c = X509Certificate.CreateFromSignedFile(path);
                try
                {
                    using (X509Certificate2 c2 = new X509Certificate2(c))
                        return c2.GetNameInfo(X509NameType.SimpleName, false);
                }
                finally { c.Reset(); }
            }
            catch { return null; }
        }

        // ---- Mark of the Web ----

        /// <summary>
        /// Reads the Zone.Identifier stream that browsers and mail clients attach to downloads ("Mark of the Web").
        /// Returns a short description, or null for files made on this PC. Only the site's host name is shown,
        /// because download URLs often carry tokens.
        /// </summary>
        public static string Origin(string path)
        {
            const uint GENERIC_READ = 0x80000000, FILE_SHARE_ALL = 7, OPEN_EXISTING = 3;
            string text;
            using (SafeFileHandle h = CreateFile(path + ":Zone.Identifier", GENERIC_READ, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                using (FileStream fs = new FileStream(h, FileAccess.Read))
                {
                    byte[] buf = new byte[(int)Math.Min(fs.Length, 8192)];
                    int n = 0, got;
                    while (n < buf.Length && (got = fs.Read(buf, n, buf.Length - n)) > 0) n += got;
                    text = Encoding.UTF8.GetString(buf, 0, n);
                }
            }

            int zone = -1; string host = null;
            foreach (string raw in text.Split('\n'))
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string key = line.Substring(0, eq).Trim(), val = line.Substring(eq + 1).Trim();
                if (key.Equals("ZoneId", StringComparison.OrdinalIgnoreCase)) int.TryParse(val, out zone);
                else if (key.Equals("HostUrl", StringComparison.OrdinalIgnoreCase) || (host == null && key.Equals("ReferrerUrl", StringComparison.OrdinalIgnoreCase)))
                {
                    Uri u;
                    if (Uri.TryCreate(val, UriKind.Absolute, out u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps))
                        host = u.Host;
                }
            }
            string from = host == null ? "" : " (" + host + ")";
            if (zone == 3) return "Downloaded from the internet" + from;
            if (zone == 4) return "From a restricted site" + from;
            if (zone == 1 || zone == 2) return "From the local network" + from;
            return null;
        }
    }
}
