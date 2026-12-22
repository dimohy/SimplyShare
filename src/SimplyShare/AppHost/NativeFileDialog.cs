using System.ComponentModel;
using System.Runtime.InteropServices;

namespace SimplyShare.AppHost;

internal static unsafe partial class NativeFileDialog
{
    private const int OfnExplorer = 0x00080000;
    private const int OfnFileMustExist = 0x00001000;
    private const int OfnPathMustExist = 0x00000800;
    private const int OfnAllowMultiSelect = 0x00000200;
    private const int OfnNoChangeDir = 0x00000008;

    private const int BufferCapacity = 65_536;

    internal static IReadOnlyList<string> PickFiles(string title, nint owner)
    {
        // OPENFILENAMEW holds pointers, including an embedded-NUL filter and file list.
        var buffer = new char[BufferCapacity];
        fixed (char* file = buffer, caption = title, filter = "모든 파일\0*.*\0\0")
        {
            var dialog = new OpenFileName
            {
                StructSize = sizeof(OpenFileName),
                Owner = owner,
                Filter = filter,
                File = file,
                MaxFile = buffer.Length,
                Title = caption,
                Flags = OfnExplorer | OfnFileMustExist | OfnPathMustExist | OfnAllowMultiSelect | OfnNoChangeDir,
            };

            if (GetOpenFileNameW(&dialog) == 0)
            {
                var error = CommDlgExtendedError();
                return error is 0 ? [] : throw new Win32Exception((int)error);
            }
        }
        return ParseSelection(buffer);
    }

    internal static IReadOnlyList<string> ParseSelection(ReadOnlySpan<char> buffer)
    {
        var end = buffer.IndexOf("\0\0");
        if (end <= 0) return [];
        var parts = buffer[..end].ToString().Split('\0');
        if (parts.Length == 1) return parts;
        var results = new string[parts.Length - 1];
        for (var i = 1; i < parts.Length; i++)
            results[i - 1] = Path.Combine(parts[0], parts[i]);
        return results;
    }

    [LibraryImport("comdlg32.dll")]
    private static partial int GetOpenFileNameW(OpenFileName* openFileName);

    [LibraryImport("comdlg32.dll")]
    private static partial uint CommDlgExtendedError();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenFileName
    {
        public int StructSize;
        public nint Owner;
        public nint Instance;
        public char* Filter;
        public char* CustomFilter;
        public int MaxCustomFilter;
        public int FilterIndex;
        public char* File;
        public int MaxFile;
        public char* FileTitle;
        public int MaxFileTitle;
        public char* InitialDir;
        public char* Title;
        public int Flags;
        public short FileOffset;
        public short FileExtension;
        public char* DefExt;
        public nint CustData;
        public nint Hook;
        public char* TemplateName;
        public nint ReservedPtr;
        public int ReservedInt;
        public int FlagsEx;
    }
}