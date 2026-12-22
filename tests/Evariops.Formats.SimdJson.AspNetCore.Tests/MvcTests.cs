using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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

    // Person has other names with SimdJson (first_name) than with System.Text.Json (firstName): they tell which one wrote.
    private static readonly Person s_ada = new() { FirstName = "ada" };

    [HttpPost("person")]
    public ActionResult<string> One(Person person) => Names([person]);

    [HttpPost("array")]
    public ActionResult<string> Array(Person[] persons) => Names(persons);

    [HttpPost("list")]
    public ActionResult<string> List(List<Person> persons) => Names(persons);

    [HttpPost("ilist")]
    public ActionResult<string> InterfaceOfList(IList<Person> persons) => Names(persons);

    [HttpPost("ireadonlylist")]
    public ActionResult<string> ReadOnlyList(IReadOnlyList<Person> persons) => Names(persons);

    [HttpPost("icollection")]
    public ActionResult<string> Collection(ICollection<Person> persons) => Names(persons);

    [HttpPost("ireadonlycollection")]
    public ActionResult<string> ReadOnlyCollection(IReadOnlyCollection<Person> persons) => Names(persons);

    [HttpPost("ienumerable")]
    public ActionResult<string> Enumerable(IEnumerable<Person> persons) => Names(persons);

    private static string Names(IEnumerable<Person?> persons) => string.Join(',', persons.Select(p => p?.FirstName ?? "null"));

    [HttpGet("written/person")]
    public ActionResult<Person> GetOne() => s_ada;

    [HttpGet("written/ok")]
    public IActionResult GetOk() => Ok(s_ada);

    [HttpGet("written/array")]
    public ActionResult<Person[]> GetArray() => new[] { s_ada };

    [HttpGet("written/list")]
    public ActionResult<List<Person>> GetList() => new List<Person> { s_ada };

    [HttpGet("written/ienumerable")]
    public IEnumerable<Person> GetEnumerable() => new[] { s_ada }.Where(p => p.FirstName is not null);

    [HttpGet("written/set")]
    public HashSet<Person> GetSet() => [s_ada];

    [HttpGet("written/oklinq")]
    public IActionResult GetQuery() => Ok(new[] { s_ada }.Select(p => p));

    [HttpGet("written/async")]
    public async IAsyncEnumerable<Person> GetAsync()
    {
        await Task.Yield();
        yield return s_ada;
    }

    [HttpGet("null/person")]
    public ActionResult<Person?> GetNull() => (Person?)null;

    [HttpGet("null/list")]
    public List<Person>? GetNullList() => null;

    [HttpGet("animal/hand")]
    public ActionResult<Animal> GetAnimal() => new Dog { Name = "rex" };

    [HttpGet("animal/hands")]
    public IEnumerable<Animal> GetAnimals() => new List<Dog> { new() { Name = "rex" } };

    [HttpGet("animal/dog")]
    public ActionResult<Dog> GetDog() => new Dog { Name = "rex" };

    [HttpGet("animal/derived")]
    public ActionResult<Person> GetDerived() => new Employee { FirstName = "ada", JobTitle = "countess" };

    [HttpGet("animal/interface")]
    public ActionResult<IPerson> GetInterface() => new(s_ada);
}

public interface IPerson;

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public partial class Person : IPerson
{
    public string? FirstName { get; set; }
}

[SimdJsonSerializable(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
public sealed partial class Employee : Person
{
    public string? JobTitle { get; set; }
}

/// <summary>A base type that writes its derived types itself, with what tells them apart.</summary>
public abstract class Animal : ISimdJsonSerializable<Animal>
{
    public static bool TryReadJson(ref SimdJsonReader reader, out Animal? value) => throw new NotSupportedException();

    public static void WriteJson(ref SimdJsonWriter writer, Animal? value)
    {
        writer.WriteRaw("{\"kind\":\"dog\",\"value\":"u8);
        Write(ref writer, (Dog?)value);
        writer.WriteEndObject();
    }

    private static void Write<T>(ref SimdJsonWriter writer, T? value) where T : ISimdJsonSerializable<T> => T.WriteJson(ref writer, value);
}

[SimdJsonSerializable]
public sealed partial class Dog : Animal
{
    public string? Name { get; set; }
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

    [Theory]
    [InlineData("person", """{"first_name":"ada"}""", "ada")]
    [InlineData("array", """[{"first_name":"ada"},null]""", "ada,null")]
    [InlineData("list", """[{"first_name":"ada"},null]""", "ada,null")]
    [InlineData("ilist", """[{"first_name":"ada"}]""", "ada")]
    [InlineData("ireadonlylist", """[{"first_name":"ada"}]""", "ada")]
    [InlineData("icollection", """[{"first_name":"ada"}]""", "ada")]
    [InlineData("ireadonlycollection", """[{"first_name":"ada"}]""", "ada")]
    [InlineData("ienumerable", """[{"first_name":"ada"}]""", "ada")]
    public async Task A_model_reads_the_same_alone_and_in_a_sequence(string path, string json, string expected)
    {
        await using Server server = await StartAsync();
        foreach (string charset in new[] { "utf-8", "utf-16" })
        {
            using HttpResponseMessage response = await server.Client.PostAsync("/mvc/" + path, new StringContent(json, Encoding.GetEncoding(charset), "application/json"), Cancel);
            Assert.Equal(expected, await response.Content.ReadAsStringAsync(Cancel));
        }
    }

    [Theory]
    [InlineData("person", false)]
    [InlineData("ok", false)]
    [InlineData("array", true)]
    [InlineData("list", true)]
    [InlineData("ienumerable", true)]
    [InlineData("set", true)]
    [InlineData("oklinq", true)]
    [InlineData("async", true)]
    public async Task A_model_is_written_the_same_alone_and_in_a_sequence(string path, bool sequence)
    {
        await using Server server = await StartAsync();
        string expected = """{"first_name":"ada"}""";
        Assert.Equal(sequence ? $"[{expected}]" : expected, await server.Client.GetStringAsync("/mvc/written/" + path, Cancel));
    }

    [Theory]
    [InlineData("person")]
    [InlineData("list")]
    public async Task A_null_result_is_a_204_as_without_SimdJson(string path)
    {
        await using Server server = await StartAsync();
        using HttpResponseMessage response = await server.Client.GetAsync("/mvc/null/" + path, Cancel);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Theory]
    [InlineData("hand", """{"kind":"dog","value":{"Name":"rex"}}""")]     // declared Animal, whose code is written by hand
    [InlineData("hands", """[{"kind":"dog","value":{"Name":"rex"}}]""")]
    [InlineData("dog", """{"Name":"rex"}""")]
    [InlineData("derived", """{"job_title":"countess","first_name":"ada"}""")]     // declared Person: generated code, which knows nothing of Employee
    [InlineData("interface", """{"first_name":"ada"}""")]
    public async Task The_type_that_writes_is_the_one_that_knows_the_value(string path, string expected)
    {
        await using Server server = await StartAsync();
        Assert.Equal(expected, await server.Client.GetStringAsync("/mvc/animal/" + path, Cancel));
    }

    [Fact]
    public async Task An_item_that_does_not_read_has_its_path_and_an_unknown_charset_is_a_415()
    {
        await using Server server = await StartAsync();
        using HttpResponseMessage response = await server.Client.PostAsync("/mvc/list", new StringContent("""[{"first_name":"ada"},{"first_name":1}]""", Encoding.UTF8, "application/json"), Cancel);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using JsonDocument problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancel));
        Assert.True(problem.RootElement.GetProperty("errors").TryGetProperty("$[1].first_name", out _));

        using var content = new ByteArrayContent("[]"u8.ToArray());
        content.Headers.TryAddWithoutValidation("Content-Type", "application/json; charset=klingon");
        using HttpResponseMessage unknown = await server.Client.PostAsync("/mvc/list", content, Cancel);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, unknown.StatusCode);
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
