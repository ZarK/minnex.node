using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage.Surfaces;

namespace Minnex.Storage.Tests;

/// <summary>contracts/fixtures/surfaces of minnex.core: the app records and the error body.</summary>
public class SurfacesFixtureTests
{
    [Theory]
    [InlineData("app-photos.json", "photos", "app", "url")]
    [InlineData("app-node.json", "node", "service", "socket")]
    [InlineData("app-node-windows.json", "node", "service", "socket")]
    [InlineData("app-contacts-stopped.json", "contacts", "tool", null)]
    [InlineData("app-user-args.json", "user", "service", null)]
    public void App_records_parse(string file, string app, string kind, string? endpoint)
    {
        var record = AppRecord.Parse(CoreFixtures.Load($"surfaces/{file}"));
        Assert.Equal(app, record.App);
        Assert.Equal(kind, record.Kind);
        if (file == "app-user-args.json")
        {
            Assert.Equal(["/opt/minnex-user/dist/bin.js", "serve"], record.Args);
        }
        else
        {
            Assert.Null(record.Args);
        }

        switch (endpoint)
        {
            case "url":
                Assert.Equal("http://127.0.0.1:53124", record.Running!.Url);
                Assert.NotNull(record.Running.TokenFile);
                Assert.Null(record.Running.Socket);
                break;
            case "socket":
                Assert.NotNull(record.Running!.Socket);
                Assert.Null(record.Running.Url);
                break;
            default:
                Assert.Null(record.Running);
                Assert.Equal(["mcp"], record.Mcp!.Args);
                break;
        }
    }

    [Fact]
    public void Every_app_record_fixture_is_covered()
    {
        var index = (JsonObject)CoreFixtures.Load("surfaces/index.json")["fixtures"]!;
        var records = index.Where(p => p.Value!.GetValue<string>() == "schemas/surfaces/app.json").Select(p => p.Key).Order().ToArray();
        Assert.Equal(new[] { "app-contacts-stopped.json", "app-node-windows.json", "app-node.json", "app-photos.json", "app-user-args.json" }, records);
    }

    [Theory]
    [InlineData("""{"format":"minnex.app/2","app":"photos"}""", "format")]
    [InlineData("""{"format":"minnex.app/1","app":"Photos","name":"x","kind":"app","version":"1","executable":"x","running":null}""", "app")]
    [InlineData("""{"format":"minnex.app/1","app":"photos","name":"x","kind":"daemon","version":"1","executable":"x","running":null}""", "kind")]
    [InlineData("""{"format":"minnex.app/1","app":"photos","name":"x","kind":"app","version":"1","executable":"x"}""", "running")]
    [InlineData("""{"format":"minnex.app/1","app":"photos","name":"x","kind":"app","version":"1","executable":"x","running":null,"extra":1}""", "extra")]
    [InlineData("""{"format":"minnex.app/1","app":"photos","name":"x","kind":"app","version":"1","executable":"x","running":{"pid":1,"startedAt":"2026-11-10T08:00:00Z","url":"http://localhost:1","tokenFile":"t"}}""", "running.url")]
    [InlineData("""{"format":"minnex.app/1","app":"photos","name":"x","kind":"app","version":"1","executable":"x","running":{"pid":1,"startedAt":"2026-11-10T08:00:00Z","url":"http://127.0.0.1:1"}}""", "running")]
    [InlineData("""{"format":"minnex.app/1","app":"node","name":"x","kind":"service","version":"1","executable":"x","running":{"pid":0,"startedAt":"2026-11-10T08:00:00Z","socket":"/s"}}""", "running.pid")]
    [InlineData("""{"format":"minnex.app/1","app":"node","name":"x","kind":"service","version":"1","executable":"x","running":{"pid":1,"startedAt":"2026-11-10T08:00:00Z","socket":"relative.sock"}}""", "running.socket")]
    [InlineData("""{"format":"minnex.app/1","app":"user","name":"x","kind":"service","version":"1","executable":"x","args":null,"running":null}""", "args")]
    [InlineData("""{"format":"minnex.app/1","app":"user","name":"x","kind":"service","version":"1","executable":"x","args":"serve","running":null}""", "args")]
    [InlineData("""{"format":"minnex.app/1","app":"user","name":"x","kind":"service","version":"1","executable":"x","args":[123],"running":null}""", "args")]
    [InlineData("""{"format":"minnex.app/1","app":"user","name":"x","kind":"service","version":"1","executable":"x","args":["ok",null],"running":null}""", "args")]
    [InlineData("""{"format":"minnex.app/1","app":"user","name":"x","kind":"service","version":"1","executable":"x","args":["ok",true],"running":null}""", "args")]
    [InlineData("""{"format":"minnex.app/1","app":"user","name":"x","kind":"service","version":"1","executable":"x","args":["ok",{}],"running":null}""", "args")]
    public void Invalid_records_name_the_wrong_field(string json, string field)
    {
        var ex = Assert.Throws<SurfaceException>(() => AppRecord.Parse(JsonNode.Parse(json)));
        Assert.Equal("invalid_input", ex.Code);
        Assert.Equal(field, ex.Field);
    }

    [Fact]
    public void App_record_args_serialize_and_round_trip()
    {
        var withArgs = new AppRecord(
            "user",
            "Minnex User",
            "service",
            "1.0.0",
            "/usr/local/bin/node",
            new McpCommand("minnex-user", ["mcp"]),
            null,
            ["/opt/minnex-user/dist/bin.js", "serve", "--label=øæå \"quoted\""]);

        var json = withArgs.ToJson();
        Assert.True(json.ContainsKey("args"));
        var parsed = AppRecord.Parse(json);
        Assert.Equal(withArgs.Args, parsed.Args);
        Assert.Equal(withArgs.Executable, parsed.Executable);

        var withEmptyArgs = withArgs with { Args = [] };
        var parsedEmpty = AppRecord.Parse(withEmptyArgs.ToJson());
        Assert.NotNull(parsedEmpty.Args);
        Assert.Empty(parsedEmpty.Args);

        var withoutArgs = withArgs with { Args = null };
        var jsonWithoutArgs = withoutArgs.ToJson();
        Assert.False(jsonWithoutArgs.ContainsKey("args"));
        Assert.Null(AppRecord.Parse(jsonWithoutArgs).Args);

        var badArgs = withArgs with { Args = ["serve", null!] };
        var ex = Assert.Throws<SurfaceException>(() => badArgs.ToJson());
        Assert.Equal("invalid_input", ex.Code);
        Assert.Equal("args", ex.Field);

        var tempApps = Directory.CreateTempSubdirectory("mxs-apps-").FullName;
        try
        {
            AppRecord.Write(withArgs, tempApps);
            var disk = AppRecord.Read("user", tempApps);
            Assert.NotNull(disk);
            Assert.Equal(withArgs.Args, disk!.Args);
        }
        finally
        {
            try { Directory.Delete(tempApps, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void Error_body_round_trips()
    {
        var body = CoreFixtures.Load("surfaces/error.json");
        var ex = SurfaceException.FromBody(body, 400);
        Assert.Equal(("invalid_input", "from: Invalid date.", "from", "Use YYYY-MM-DD.", 400), (ex.Code, ex.Message, ex.Field, ex.Hint, ex.Status));
        Assert.True(JsonNode.DeepEquals(body, ex.Body()));
    }
}
