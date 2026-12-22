using System.Diagnostics.CodeAnalysis;
using Evariops.Formats.SimdJson.AspNetCore.Internal;
using Microsoft.Extensions.DependencyInjection;

namespace Evariops.Formats.SimdJson.AspNetCore;

/// <summary>SimdJson for MVC controllers.</summary>
public static class SimdJsonMvcBuilderExtensions
{
    /// <summary>
    /// Reads request bodies and writes results with SimdJson for the model types that have its code (marked
    /// <see cref="SimdJsonSerializableAttribute"/>), alone, in an array, a list or another sequence; System.Text.Json keeps
    /// the others, <c>ProblemDetails</c> included.
    /// </summary>
    /// <param name="builder">The MVC builder: <c>services.AddControllers()</c>.</param>
    /// <returns>The builder.</returns>
    /// <remarks>
    /// A body that does not read leaves its error in the model state, under the JSON path of the value at fault
    /// (<c>$.items[3].id</c>), as System.Text.Json's formatter does: <c>[ApiController]</c> then answers 400. A result is
    /// written as its own type when that type has code, as its declared type otherwise, or when the code of the declared
    /// type is written by hand: a base type that tells its derived types apart.
    /// </remarks>
    [RequiresDynamicCode(Messages.Mvc)]
    public static IMvcBuilder AddSimdJsonFormatters(this IMvcBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.AddMvcOptions(options =>
        {
            options.InputFormatters.Insert(0, new SimdJsonInputFormatter());
            options.OutputFormatters.Insert(0, new SimdJsonOutputFormatter());
        });
    }
}
