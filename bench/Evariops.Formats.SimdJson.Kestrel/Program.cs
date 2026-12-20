using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Evariops.Formats.SimdJson;
using Evariops.Formats.SimdJson.AspNetCore;
using Evariops.Formats.SimdJson.Kestrel;

// SimdJson against System.Text.Json behind Kestrel: one minimal API, the same model, each library on its idiomatic path.
//
//   read   POST /read           the body binds to a Batch ([FromBody] with System.Text.Json's source generator, or
//                               Evariops.Formats.SimdJson.AspNetCore's SimdJsonBody<Batch>), and the answer is {"count":N}
//   write  GET  /write/{size}   a Batch written as the response (TypedResults.Ok, or SimdJsonResults.Json)
//
// Each measure starts a server of its own, pinned to a few cores, and loads it with wrk from other cores: the best of
// three runs after a warm-up. Allocations and CPU time are the server's, per request.
//
//   dotnet run -c Release --project bench/Evariops.Formats.SimdJson.Kestrel -- run [options]
//
//   --server-cpus 0-3     the server's logical processors (taskset): pick cores whose SMT siblings stay idle
//   --client-cpus 8-15    wrk's, on other cores, ideally another L3 cache
//   --connections 64      wrk's connections
//   --duration 10         seconds of each run
//   --sizes 200,2000,...  body sizes, in bytes
//
//   serve stj|simdjson <port>    the server alone, which run starts

return args.Length > 0 && args[0] == "serve"
    ? Server.Run(args[1], int.Parse(args[2], CultureInfo.InvariantCulture))
    : await Runner.RunAsync(args);

internal static class Server
{
    public static int Run(string json, int port)
    {
        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.ListenLocalhost(port);
            options.Limits.MaxRequestBodySize = 8 << 20;
        });
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Insert(0, BenchJsonContext.Default));
        WebApplication app = builder.Build();

        Dictionary<int, Batch> batches = Payloads.Sizes.ToDictionary(size => size, Payloads.Batch);
        switch (json)
        {
            case "stj":
                app.MapPost("/read", (Batch batch) => new CountResult(batch.Items!.Count));
                app.MapGet("/write/{size:int}", (int size) => TypedResults.Ok(batches[size]));
                break;
            case "simdjson":
                app.MapPost("/read", (SimdJsonBody<Batch> body) => new CountResult(body.Value!.Items!.Count));
                app.MapGet("/write/{size:int}", (int size) => SimdJsonResults.Json(batches[size]));
                break;
            default:
                throw new ArgumentException($"Unknown library {json}: stj or simdjson.");
        }

        // Plain text, so that reading the figures runs neither library.
        app.MapGet("/stats", () =>
        {
            using var process = Process.GetCurrentProcess();
            return Results.Text(string.Create(CultureInfo.InvariantCulture,
                $"{GC.GetTotalAllocatedBytes(false)} {process.TotalProcessorTime.Ticks} {process.PeakWorkingSet64} {GC.CollectionCount(0)} {GC.CollectionCount(1)} {GC.CollectionCount(2)}"));
        });

        app.Run();
        return 0;
    }
}

internal readonly record struct Stats(long Allocated, long CpuTicks, long PeakWorkingSet, int Gen0, int Gen1, int Gen2)
{
    public static Stats Parse(string text)
    {
        long[] v = text.Split(' ').Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        return new Stats(v[0], v[1], v[2], (int)v[3], (int)v[4], (int)v[5]);
    }
}

internal sealed record Measure(double RequestsPerSecond, double CpuMicrosPerRequest, double BytesPerRequest, long PeakWorkingSet, int Gen2);

internal static partial class Runner
{
    public static async Task<int> RunAsync(string[] args)
    {
        string serverCpus = Option(args, "--server-cpus", "0-3");
        string clientCpus = Option(args, "--client-cpus", "8-15");
        int connections = int.Parse(Option(args, "--connections", "64"), CultureInfo.InvariantCulture);
        int duration = int.Parse(Option(args, "--duration", "10"), CultureInfo.InvariantCulture);
        int[] sizes = Option(args, "--sizes", string.Join(',', Payloads.Sizes)).Split(',').Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToArray();
        int clientThreads = CountCpus(clientCpus);

        string work = Directory.CreateTempSubdirectory("simdjson-kestrel-").FullName;
        try
        {
            Console.WriteLine($".NET {Environment.Version}, server on CPUs {serverCpus}, wrk on CPUs {clientCpus} ({clientThreads} threads, {connections} connections), {duration} s per run, best of 3");
            Console.WriteLine();
            Console.WriteLine("| Operation | Body | System.Text.Json | SimdJson | Gain | CPU per request, STJ / SimdJson | Allocated per request, STJ / SimdJson | Peak memory, STJ / SimdJson |");
            Console.WriteLine("|:--|--:|--:|--:|--:|--:|--:|--:|");
            foreach (string operation in new[] { "read", "write" })
            {
                foreach (int size in sizes)
                {
                    string script = WriteScript(work, operation, size);
                    Measure stj = await MeasureAsync("stj", operation, size, script, serverCpus, clientCpus, clientThreads, connections, duration);
                    Measure simd = await MeasureAsync("simdjson", operation, size, script, serverCpus, clientCpus, clientThreads, connections, duration);
                    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"| {operation} | {Bytes(size)} | {stj.RequestsPerSecond:N0} req/s | {simd.RequestsPerSecond:N0} req/s | {(simd.RequestsPerSecond / stj.RequestsPerSecond - 1) * 100:+0;-0} % | {Micros(stj.CpuMicrosPerRequest)} / {Micros(simd.CpuMicrosPerRequest)} | {Bytes(stj.BytesPerRequest)} / {Bytes(simd.BytesPerRequest)} | {Bytes(stj.PeakWorkingSet)} / {Bytes(simd.PeakWorkingSet)} |"));
                }
            }
            return 0;
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static async Task<Measure> MeasureAsync(string json, string operation, int size, string script, string serverCpus,
        string clientCpus, int threads, int connections, int duration)
    {
        int port = FreePort();
        using Process server = Start("taskset", ["-c", serverCpus, Environment.ProcessPath!, "serve", json, port.ToString(CultureInfo.InvariantCulture)]);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://localhost:{port}") };
            await WaitForAsync(http, server);
            await CheckAsync(http, operation, size);

            string url = operation == "read" ? $"http://localhost:{port}/read" : $"http://localhost:{port}/write/{size}";
            string[] wrk = ["-c", clientCpus, "wrk", "-t", threads.ToString(CultureInfo.InvariantCulture), "-c", connections.ToString(CultureInfo.InvariantCulture), "-s", script];
            await RunWrkAsync([.. wrk, "-d", "5s", url]);   // warm-up: JIT tiers, buffers, pools

            Measure? best = null;
            for (int run = 0; run < 3; run++)
            {
                Stats before = Stats.Parse(await http.GetStringAsync("/stats"));
                (double rps, long requests) = await RunWrkAsync([.. wrk, "-d", $"{duration}s", url]);
                Stats after = Stats.Parse(await http.GetStringAsync("/stats"));
                var measure = new Measure(rps,
                    (after.CpuTicks - before.CpuTicks) / 10.0 / requests,
                    (double)(after.Allocated - before.Allocated) / requests,
                    after.PeakWorkingSet,
                    after.Gen2 - before.Gen2);
                if (best is null || measure.RequestsPerSecond > best.RequestsPerSecond)
                {
                    best = measure;
                }
            }
            return best!;
        }
        finally
        {
            server.Kill(entireProcessTree: true);
            await server.WaitForExitAsync();
        }
    }

    /// <summary>Checks that the server answers right before measuring it.</summary>
    private static async Task CheckAsync(HttpClient http, string operation, int size)
    {
        Batch expected = Payloads.Batch(size);
        if (operation == "read")
        {
            using var content = new ByteArrayContent(SimdJsonSerializer.SerializeToUtf8Bytes(expected));
            content.Headers.ContentType = new("application/json");
            using HttpResponseMessage response = await http.PostAsync("/read", content);
            string text = await response.Content.ReadAsStringAsync();
            if (text != $"{{\"count\":{expected.Items!.Count}}}")
            {
                throw new InvalidOperationException($"POST /read answered {(int)response.StatusCode} {text}");
            }
        }
        else
        {
            byte[] body = await http.GetByteArrayAsync($"/write/{size}");
            Batch? read = new SimdJsonParser().Deserialize<Batch>(body);
            if (read?.Items?.Count != expected.Items!.Count || read.Items[^1].Name != expected.Items[^1].Name)
            {
                throw new InvalidOperationException($"GET /write/{size} wrote another batch");
            }
        }
    }

    private static string WriteScript(string directory, string operation, int size)
    {
        string script = Path.Combine(directory, $"{operation}-{size}.lua");
        if (operation == "read")
        {
            string body = Path.Combine(directory, $"body-{size}.json");
            File.WriteAllBytes(body, SimdJsonSerializer.SerializeToUtf8Bytes(Payloads.Batch(size)));
            File.WriteAllText(script, $"""
                local file = io.open("{body}", "rb")
                wrk.method = "POST"
                wrk.body = file:read("*a")
                file:close()
                wrk.headers["Content-Type"] = "application/json"
                """);
        }
        else
        {
            File.WriteAllText(script, "wrk.method = \"GET\"\n");
        }
        return script;
    }

    private static async Task<(double RequestsPerSecond, long Requests)> RunWrkAsync(string[] arguments)
    {
        using Process wrk = Start("taskset", arguments, redirect: true);
        string output = await wrk.StandardOutput.ReadToEndAsync();
        await wrk.WaitForExitAsync();
        if (wrk.ExitCode != 0 || output.Contains("Non-2xx", StringComparison.Ordinal) || output.Contains("Socket errors", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("wrk failed:\n" + output);
        }
        double rps = double.Parse(RequestsPerSecond().Match(output).Groups[1].Value, CultureInfo.InvariantCulture);
        long requests = long.Parse(Requests().Match(output).Groups[1].Value, CultureInfo.InvariantCulture);
        return (rps, requests);
    }

    private static async Task WaitForAsync(HttpClient http, Process server)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(60))
        {
            if (server.HasExited)
            {
                throw new InvalidOperationException($"The server exited with code {server.ExitCode}.");
            }
            try
            {
                await http.GetStringAsync("/stats");
                return;
            }
            catch (HttpRequestException)
            {
                await Task.Delay(100);
            }
        }
        throw new TimeoutException("The server did not start within a minute.");
    }

    /// <summary>A port nothing listens on, which the system picks.</summary>
    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static Process Start(string file, string[] arguments, bool redirect = false)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = redirect, UseShellExecute = false };
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }
        return Process.Start(info) ?? throw new InvalidOperationException($"{file} did not start.");
    }

    private static int CountCpus(string list) => list.Split(',').Sum(part =>
    {
        string[] range = part.Split('-');
        return range.Length == 1 ? 1 : int.Parse(range[1], CultureInfo.InvariantCulture) - int.Parse(range[0], CultureInfo.InvariantCulture) + 1;
    });

    private static string Option(string[] args, string name, string fallback)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
    }

    private static string Bytes(double bytes) => bytes switch
    {
        >= 1_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1_000_000:0.#} MB"),
        >= 1_000 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1_000:0.#} KB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes:0} B"),
    };

    private static string Micros(double micros) => micros >= 1000
        ? string.Create(CultureInfo.InvariantCulture, $"{micros / 1000:0.00} ms")
        : string.Create(CultureInfo.InvariantCulture, $"{micros:0.0} µs");

    [GeneratedRegex(@"Requests/sec:\s+([0-9.]+)")]
    private static partial Regex RequestsPerSecond();

    [GeneratedRegex(@"(\d+) requests in")]
    private static partial Regex Requests();
}
