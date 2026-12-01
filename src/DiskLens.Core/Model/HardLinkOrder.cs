namespace DiskLens.Core.Model;

/// <summary>
/// The deterministic primary hard-link rule shared by every engine and by live updates: among the links of one file,
/// the link whose parent directory has the smallest <b>48-bit record number</b> is primary; ties are broken by ordinal
/// name. The other links are <see cref="NodeFlags.HardLinkSecondary"/> and excluded from totals.
/// </summary>
/// <remarks>The sequence number (high 16 bits of a file reference) is deliberately ignored, so the MFT engine (parent
/// references from $FILE_NAME) and the directory engine (FileId of the parent directory) always pick the same link.</remarks>
public static class HardLinkOrder
{
    public static int Compare(ulong parentRefA, ReadOnlySpan<char> nameA, ulong parentRefB, ReadOnlySpan<char> nameB)
    {
        ulong a = parentRefA & FrnMap.RecordMask, b = parentRefB & FrnMap.RecordMask;
        if (a != b) return a < b ? -1 : 1;
        return nameA.SequenceCompareTo(nameB);
    }
}
