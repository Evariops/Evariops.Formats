namespace Evariops.Formats.Parquet.Thrift;

/// <summary>The fields of a struct that were read, a bit per id, held to those the standard requires.</summary>
internal static class FieldSet
{
    /// <summary>The bit of field <paramref name="id"/>; none past 31, which no structure of the standard requires and whose shift would wrap onto another's.</summary>
    internal static uint Of(short id) => (uint)id < 32 ? 1u << id : 0;

    /// <summary>Refuses a struct that lacks one of <paramref name="required"/>, as <paramref name="message"/> says.</summary>
    internal static void Require(uint read, uint required, string message)
    {
        if ((read & required) != required)
        {
            ParquetThrow.Format(message);
        }
    }
}
