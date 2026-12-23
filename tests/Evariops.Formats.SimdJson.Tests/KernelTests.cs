using System.Runtime.InteropServices;
using System.Text;
using Evariops.Formats.SimdJson.Internal;

namespace Evariops.Formats.SimdJson.Tests;

/// <summary>
/// The tests run every kernel the machine supports, and pass without a word on one that supports few. CI says which ones
/// ran: in the summary of its run, and by naming the best kernel that each pass is for.
/// </summary>
public class KernelTests
{
    /// <summary>
    /// The best kernel that this run must have, <c>Avx2</c> for instance. CI sets it when it turns instruction sets off
    /// (docs/simdjson/testing.md): strings and numbers follow the processor rather than the kernel a test asks for, so
    /// that these runs are what tests their narrower paths. A switch that stops working fails here.
    /// </summary>
    private const string ExpectedKernel = "SIMDJSON_EXPECTED_KERNEL";

    [Fact]
    public void The_best_kernel_is_the_one_this_run_is_for()
    {
        string? expected = Environment.GetEnvironmentVariable(ExpectedKernel);
        if (!string.IsNullOrEmpty(expected))
        {
            Assert.Equal(expected, SimdJsonParser.BestImplementation.ToString());
        }

        string? summary = Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY");
        if (!string.IsNullOrEmpty(summary))
        {
            string kernels = string.Join(", ", Kernels.Supported.Reverse());
            string strings = StringParser.UsesEscapeBlocks ? "AVX-512 strings" : "no AVX-512 strings";
            string numbers = NumberBatch.IsSupported ? "AVX-512 numbers" : NumberBatchAvx2.IsSupported ? "AVX2 numbers" : NumberParser.HasRuns ? "NEON numbers" : "scalar numbers";
            Append(summary, $"- {RuntimeInformation.FrameworkDescription}, {RuntimeInformation.OSArchitecture}: {kernels}; {strings}, {numbers}\n");
        }
    }

    /// <summary>Adds a line to a file that the runs for .NET 10 and .NET 11 share, at the same time.</summary>
    private static void Append(string path, string line)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None);
                file.Write(Encoding.UTF8.GetBytes(line));
                return;
            }
            catch (IOException) when (attempt < 100)
            {
                Thread.Sleep(20);
            }
        }
    }
}
