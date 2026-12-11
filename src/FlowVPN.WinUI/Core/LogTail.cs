using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FlowVPN;

internal sealed class LogTail(int lineCount)
{
    const int MaxBytes = 100_000;
    string? previousPath;
    Stamp? previousStamp;
    public string Text { get; private set; } = "";
    public bool Exists { get; private set; }

    readonly record struct Stamp(uint Volume, uint FileHigh, uint FileLow, uint WriteHigh, uint WriteLow, long Length);

    [StructLayout(LayoutKind.Sequential)]
    struct FileInformation
    {
        public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, FileHigh, FileLow;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    public void Clear()
    {
        previousPath = null;
        previousStamp = null;
        Exists = false;
        Text = "";
    }

    public bool Refresh(string path, bool force)
    {
        bool changed = Exists;
        if (File.Exists(path))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                Stamp? stamp = GetFileInformationByHandle(stream.SafeFileHandle, out var info)
                    ? new(info.Volume, info.FileHigh, info.FileLow, info.WriteHigh, info.WriteLow, ((long)info.SizeHigh << 32) | info.SizeLow)
                    : null;
                if (!force && stamp.HasValue && stamp == previousStamp && previousPath == path)
                    return false;
                string next = Read(stream, lineCount);
                changed = !Exists || next != Text;
                previousStamp = stamp;
                previousPath = path;
                Exists = true;
                Text = next;
                return changed;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        Clear();
        return changed;
    }

    internal static string Read(FileStream stream, int lines)
    {
        long end = stream.Length;
        int capacity = (int)Math.Min(end, MaxBytes);
        if (lines <= 0 || capacity == 0)
            return "";
        byte[] buffer = ArrayPool<byte>.Shared.Rent(capacity);
        int start = capacity;
        try
        {
            int remaining = lines;
            while (start > 0)
            {
                int previous = start;
                start = Math.Max(0, start - 4096);
                stream.Position = end - capacity + start;
                stream.ReadExactly(buffer.AsSpan(start, previous - start));
                for (int i = previous - 1; i >= start; i--)
                    if (i != capacity - 1 && buffer[i] == (byte)'\n' && --remaining == 0)
                        return Decode(buffer.AsSpan(i + 1, capacity - i - 1));
            }
            int first = 0;
            if (end > capacity)
            {
                stream.Position = end - capacity - 1;
                if (stream.ReadByte() != '\n')
                {
                    // The byte budget cut through the first line, possibly through a UTF-8 rune.
                    int newline = buffer.AsSpan(0, capacity).IndexOf((byte)'\n');
                    if (newline == -1)
                        return "";
                    first = newline + 1;
                }
            }
            else if (buffer.AsSpan(0, capacity).StartsWith(Encoding.UTF8.Preamble))
                first = Encoding.UTF8.Preamble.Length;
            return Decode(buffer.AsSpan(first, capacity - first));
        }
        finally
        {
            buffer.AsSpan(start, capacity - start).Clear();
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    static string Decode(ReadOnlySpan<byte> bytes)
    {
        // A writer may still be appending the last character.
        for (int i = bytes.Length - 1; i >= Math.Max(0, bytes.Length - 4); i--)
        {
            if ((bytes[i] & 0xC0) == 0x80)
                continue;
            if (Rune.DecodeFromUtf8(bytes[i..], out _, out _) == OperationStatus.NeedMoreData)
                bytes = bytes[..i];
            break;
        }
        return Encoding.UTF8.GetString(bytes);
    }
}
