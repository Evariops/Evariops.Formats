using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Evariops.Formats.SimdJson.AspNetCore.Tests;

[ApiController]
[Route("mvc")]
public sealed class OrdersController : ControllerBase
{
    [HttpPost]
    public ActionResult<Order> Post(Order order) => order;

    [HttpGet("plain")]
    public ActionResult<Dictionary<string, int>> Plain() => new Dictionary<string, int> { ["a"] = 1 };

    [HttpGet("problem")]
    public IActionResult Problem() => NotFound();
}

public class MvcTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private static Task<Server> StartAsync() => Server.StartAsync(
        app => app.MapControllers(),
        services => services.AddControllers().AddApplicationPart(typeof(OrdersController).Assembly).AddSimdJsonFormatters());

    [Fact]
    public async Task Controllers_read_and_write_with_SimdJson()
    {
        await using Server server = await StartAsync();
        const string json = """{"id":7,"customer":"ada","lines":[{"product":"p","quantity":2}]}""";
        using HttpResponseMessage response = await server.Client.PostAsync("/mvc", new StringContent(json, Encoding.UTF8, "application/json"), Cancel);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(json, await response.Content.ReadAsStringAsync(Cancel));
    }

    [Fact]
    public async Task A_body_that_does_not_read_is_a_400_with_its_path()
    {
        await using Server server = await StartAsync();
        using HttpResponseMessage response = await server.Client.PostAsync("/mvc",
            new StringContent("""{"id":7,"lines":[{"quantity":"two"}]}""", Encoding.UTF8, "application/json"), Cancel);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty("$.lines[0].quantity", out _));
    }

    [Fact]
    public async Task Other_types_stay_with_System_Text_Json()
    {
        await using Server server = await StartAsync();
        Assert.Equal("""{"a":1}""", await server.Client.GetStringAsync("/mvc/plain", Cancel));
        using HttpResponseMessage problem = await server.Client.GetAsync("/mvc/problem", Cancel);
        Assert.Equal(HttpStatusCode.NotFound, problem.StatusCode);
        Assert.Contains("\"status\":404", await problem.Content.ReadAsStringAsync(Cancel));
    }
}
