namespace Evariops.Formats.SimdJson;

/// <summary>
/// The order in which the items of arrays are written, when it is not that of the document:
/// <see cref="SimdJsonElement.WriteTo{TOrder}(ref SimdJsonWriter, TOrder)"/>.
/// </summary>
public interface ISimdJsonItemOrder
{
    /// <summary>
    /// Puts the items of an array in the order in which they are to be written. It is called for each array of two items or more,
    /// an outer one before those that it holds.
    /// </summary>
    /// <param name="positions">
    /// Each item by its position in the array: 0, 1, 2 and so on, as in the document. One that is put there twice is written twice,
    /// and one that is no longer there is not. Anything that is not the position of an item is an error.
    /// </param>
    void Arrange(Span<int> positions);
}
