using System.Diagnostics.CodeAnalysis;
using Evariops.Formats.SimdJson.AspNetCore.Internal;
using Microsoft.Extensions.DependencyInjection;

namespace Evariops.Formats.SimdJson.AspNetCore;

/// <summary>SimdJson for MVC controllers.</summary>
public static class SimdJsonMvcBuilderExtensions
{
    /// <summary>
    /// Reads request bodies and writes results with SimdJson for the model types that have its code (marked
    /// <see cref="SimdJsonSerializableAttribute"/>); System.Text.Json keeps the others, <c>ProblemDetails</c> included.
    /// </summary>
    /// <param name="builder">The MVC builder: <c>services.AddControllers()</c>.</param>
    /// <returns>The builder.</returns>
    /// <remarks>
    /// A body that does not read leaves its error in the model state, under the JSON path of the value at fault
    /// (<c>$.items[3].id</c>), as System.Text.Json's formatter does: <c>[ApiController]</c> then answers 400.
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
