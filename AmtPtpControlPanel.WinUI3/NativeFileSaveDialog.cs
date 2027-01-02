using System;
using System.Runtime.InteropServices;

namespace AmtPtpControlPanel.WinUI3
{
    /// <summary>
    /// Win32 Save File dialog wrapper that works reliably in elevated (requireAdministrator)
    /// unpackaged WinUI 3 desktop applications without WinRT COM broker restrictions.
    /// </summary>
    internal static class NativeFileSaveDialog
    {
        private const int OFN_OVERWRITEPROMPT = 0x00000002;
        private const int OFN_NOCHANGEDIR = 0x00000008;
        private const int OFN_PATHMUSTEXIST = 0x00000800;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OPENFILENAME
        {
            public int lStructSize;
            public IntPtr hwndOwner;
            public IntPtr hInstance;
            public string? lpstrFilter;
            public IntPtr lpstrCustomFilter;
            public int nMaxCustFilter;
            public int nFilterIndex;
            public IntPtr lpstrFile;
            public int nMaxFile;
            public IntPtr lpstrFileTitle;
            public int nMaxFileTitle;
            public string? lpstrInitialDir;
            public string? lpstrTitle;
            public int Flags;
            public short nFileOffset;
            public short nFileExtension;
            public string? lpstrDefExt;
            public IntPtr lCustData;
            public IntPtr lpfnHook;
            public string? lpTemplateName;
            public IntPtr pvReserved;
            public int dwReserved;
            public int FlagsEx;
        }

        [DllImport("comdlg32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetSaveFileNameW(ref OPENFILENAME ofn);

        public static string? ShowZipSaveDialog(IntPtr ownerHwnd, string defaultFileName, string dialogTitle)
        {
            const int maxChars = 4096;
            IntPtr fileBuffer = Marshal.AllocHGlobal(maxChars * sizeof(char));
            try
            {
                byte[] zero = new byte[maxChars * sizeof(char)];
                Marshal.Copy(zero, 0, fileBuffer, zero.Length);

                char[] initialChars = defaultFileName.ToCharArray();
                int copyLen = Math.Min(initialChars.Length, maxChars - 1);
                Marshal.Copy(initialChars, 0, fileBuffer, copyLen);

                OPENFILENAME ofn = new OPENFILENAME
                {
                    lStructSize = Marshal.SizeOf<OPENFILENAME>(),
                    hwndOwner = ownerHwnd,
                    lpstrFilter = "ZIP Archive (*.zip)\0*.zip\0All Files (*.*)\0*.*\0\0",
                    nFilterIndex = 1,
                    lpstrFile = fileBuffer,
                    nMaxFile = maxChars,
                    lpstrTitle = dialogTitle,
                    lpstrDefExt = "zip",
                    Flags = OFN_OVERWRITEPROMPT | OFN_PATHMUSTEXIST | OFN_NOCHANGEDIR
                };

                if (!GetSaveFileNameW(ref ofn))
                    return null;

                return Marshal.PtrToStringUni(fileBuffer);
            }
            finally
            {
                Marshal.FreeHGlobal(fileBuffer);
            }
        }
    }
}
