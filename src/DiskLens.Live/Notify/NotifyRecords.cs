using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace DiskLens.Live.Notify;

/// <summary>FILE_ACTION_* values of ReadDirectoryChanges notifications.</summary>
public enum FileAction : uint
{
    Added = 1,
    Removed = 2,
    Modified = 3,
    RenamedOldName = 4,
    RenamedNewName = 5,
}

/// <summary>FILE_NOTIFY_CHANGE_* filter bits.</summary>
public static class NotifyFilter
{
    public const uint FileName = 0x1;
    public const uint DirName = 0x2;
    public const uint Attributes = 0x4;
    public const uint Size = 0x8;
    public const uint LastWrite = 0x10;
    public const uint Default = FileName | DirName | Attributes | Size | LastWrite;
}

/// <summary>One notification. <see cref="RelativePath"/> is relative to the watched root.</summary>
/// <param name="FileId">64-bit file reference (extended notifications on NTFS only; else 0).</param>
/// <param name="ParentFileId">Parent's file reference (extended only).</param>
/// <param name="Attributes">FILE_ATTRIBUTE_* (extended only; 0 = unknown).</param>
public readonly record struct DirChangeEvent(FileAction Action, string RelativePath, ulong FileId = 0, ulong ParentFileId = 0, uint Attributes = 0);

/// <summary>Parses FILE_NOTIFY_INFORMATION / FILE_NOTIFY_EXTENDED_INFORMATION buffers.</summary>
/// <remarks>
/// FILE_NOTIFY_INFORMATION: NextEntryOffset u32 @0, Action u32 @4, FileNameLength u32 @8 (bytes), FileName @12.
/// FILE_NOTIFY_EXTENDED_INFORMATION: NextEntryOffset @0, Action @4, CreationTime @8, LastModificationTime @16,
/// LastChangeTime @24, LastAccessTime @32, AllocatedLength @40, FileSize @48, FileAttributes @56,
/// ReparsePointTag/EaSize @60, FileId @64, ParentFileId @72, FileNameLength @80, FileName @84.
/// Sizes in notifications are never applied; the applier re-queries the file.
/// </remarks>
public static class NotifyParser
{
    public const int BasicHeader = 12;
    public const int ExtendedHeader = 84;

    /// <summary>Appends the events of <paramref name="buffer"/>; returns the number parsed. Stops at a malformed entry.</summary>
    public static int Parse(ReadOnlySpan<byte> buffer, bool extended, List<DirChangeEvent> output)
    {
        int header = extended ? ExtendedHeader : BasicHeader;
        int nameLenOffset = extended ? 80 : 8;
        int offset = 0, count = 0;
        while (offset + header <= buffer.Length)
        {
            ReadOnlySpan<byte> e = buffer[offset..];
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(e);
            uint action = BinaryPrimitives.ReadUInt32LittleEndian(e[4..]);
            int nameBytes = (int)BinaryPrimitives.ReadUInt32LittleEndian(e[nameLenOffset..]);
            if ((nameBytes & 1) != 0 || header + nameBytes > e.Length) break;
            if (next != 0 && next < header + nameBytes) break; // overlapping entries: malformed
            if (action is >= 1 and <= 5 && nameBytes > 0)
            {
                ReadOnlySpan<char> name = MemoryMarshal.Cast<byte, char>(e.Slice(header, nameBytes));
                if (extended)
                {
                    output.Add(new DirChangeEvent((FileAction)action, new string(name),
                        BinaryPrimitives.ReadUInt64LittleEndian(e[64..]),
                        BinaryPrimitives.ReadUInt64LittleEndian(e[72..]),
                        BinaryPrimitives.ReadUInt32LittleEndian(e[56..])));
                }
                else
                {
                    output.Add(new DirChangeEvent((FileAction)action, new string(name)));
                }
                count++;
            }
            if (next == 0) break;
            offset += (int)next;
        }
        return count;
    }
}
