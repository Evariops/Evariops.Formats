using System.Buffers;

namespace Evariops.Formats.SimdJson.Tests.Serialization;

/// <summary>An output that never gives more than it is asked.</summary>
internal sealed class ExactBufferWriter : IBufferWriter<byte>
{
    private byte[] _bytes = new byte[256];
    private int _count;

    public ReadOnlySpan<byte> Written => _bytes.AsSpan(0, _count);

    public void Advance(int count) => _count += count;

    public Memory<byte> GetMemory(int sizeHint = 0) => throw new NotSupportedException();

    public Span<byte> GetSpan(int sizeHint = 0)
    {
        int size = Math.Max(sizeHint, 1);
        if (_bytes.Length - _count < size)
        {
            Array.Resize(ref _bytes, Math.Max(_bytes.Length * 2, _count + size));
        }
        return _bytes.AsSpan(_count, size);
    }
}
