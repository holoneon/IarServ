using System.Text;

namespace IarServ.Archive;

/// <summary>
/// Port of OpenSim.Framework.Serialization.TarArchiveWriter: the same header layout,
/// GNU ././@LongLink entries for paths over 100 bytes, and directories as '5' entries.
/// Paths are written as UTF-8 (OpenSim writes ASCII, which turns non-ASCII folder names into '?').
/// </summary>
public sealed class TarArchiveWriter : IArchiveEntryWriter
{
    private readonly Stream _s;
    private static readonly byte[] Zero512 = new byte[512];

    public TarArchiveWriter(Stream s) => _s = s;

    public long BytesWritten { get; private set; }

    public void WriteDir(string dirName)
    {
        if (!dirName.EndsWith('/')) dirName += "/";
        WriteFile(dirName, Array.Empty<byte>());
    }

    public void WriteFile(string filePath, string data) => WriteFile(filePath, Encoding.UTF8.GetBytes(data));

    public void WriteFile(string filePath, byte[] data)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(filePath);
        if (nameBytes.Length > 100)
            WriteEntry(Encoding.ASCII.GetBytes("././@LongLink"), nameBytes, 'L');

        WriteEntry(nameBytes, data, filePath.EndsWith('/') ? '5' : '0');
    }

    /// <summary>Two empty blocks mark end of archive. Does not close the underlying stream.</summary>
    public void Close()
    {
        Write(Zero512);
        Write(Zero512);
        _s.Flush();
    }

    private void WriteEntry(byte[] nameBytes, byte[] data, char fileType)
    {
        byte[] header = new byte[512];

        Array.Copy(nameBytes, header, Math.Min(nameBytes.Length, 100));
        Ascii("0000777", header, 100);          // mode
        Ascii("0000764", header, 108);          // uid
        Ascii("0000764", header, 116);          // gid
        Octal(data.Length, 11, header, 124);    // size
        Ascii("11017037332", header, 136);      // mtime (OpenSim uses a fixed value)
        header[156] = (byte)fileType;
        Ascii("0000000", header, 329);          // devmajor
        Ascii("0000000", header, 337);          // devminor

        Ascii("        ", header, 148);         // checksum placeholder
        int checksum = 0;
        foreach (byte b in header) checksum += b;
        Octal(checksum, 6, header, 148);
        header[154] = 0;

        Write(header);
        if (data.Length > 0)
        {
            Write(data);
            int pad = (512 - data.Length % 512) % 512;
            if (pad > 0) _s.Write(Zero512, 0, pad);
            BytesWritten += pad;
        }
    }

    private void Write(byte[] b) { _s.Write(b, 0, b.Length); BytesWritten += b.Length; }

    private static void Ascii(string s, byte[] dst, int off) => Encoding.ASCII.GetBytes(s, 0, s.Length, dst, off);

    private static void Octal(long value, int width, byte[] dst, int off) =>
        Ascii(Convert.ToString(value, 8).PadLeft(width, '0'), dst, off);
}

public interface IArchiveEntryWriter
{
    void WriteDir(string path);
    void WriteFile(string path, string data);
    void WriteFile(string path, byte[] data);
    void Close();
}
