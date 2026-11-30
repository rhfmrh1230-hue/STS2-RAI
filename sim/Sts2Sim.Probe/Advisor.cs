using System.Net;
using System.Text;
using System.Text.Json;
using Sts2Sim.Learning;
using Encoder = Sts2Sim.Learning.Encoder;

static partial class Modes
{
    public static async Task<int> Advisor()
    {
        var statePath = EnvValue("ADVISOR_STATE");
        using var model = new OnnxModel(EnvValue("NET_MODEL"));
        using var server = new HttpListener();
        server.Prefixes.Add("http://127.0.0.1:8766/");
        server.Prefixes.Add("http://localhost:8766/");
        server.Start();
        Console.WriteLine("http://localhost:8766");
        string? previous = null;
        string advice = "{}";

        while (true)
        {
            var request = await server.GetContextAsync();
            using var response = request.Response;
            response.Headers["Cache-Control"] = "no-store";
            try
            {
                switch (request.Request.Url?.AbsolutePath)
                {
                    case "/":
                        response.ContentType = "text/html; charset=utf-8";
                        await response.OutputStream.WriteAsync(await File.ReadAllBytesAsync("tools/live/index.html"));
                        break;
                    case "/instant":
                        response.ContentType = "text/html; charset=utf-8";
                        await response.OutputStream.WriteAsync(await File.ReadAllBytesAsync("tools/live/advisor.html"));
                        break;
                    case "/plan.json" or "/honest.json" or "/choices.json" or "/names_ko.json":
                        response.ContentType = "application/json; charset=utf-8";
                        var name = request.Request.Url.AbsolutePath[1..];
                        var directory = Environment.GetEnvironmentVariable("ADVISOR_ORACLE_OUT") ?? "_userdata/live";
                        var path = Path.Combine(name == "names_ko.json" ? "_userdata/live" : directory, name);
                        await response.OutputStream.WriteAsync(File.Exists(path) ? await File.ReadAllBytesAsync(path) : "{}"u8.ToArray());
                        break;
                    case "/advice":
                        response.ContentType = "application/json; charset=utf-8";
                        string json = DateTime.UtcNow - File.GetLastWriteTimeUtc(statePath) < TimeSpan.FromSeconds(4)
                            ? await File.ReadAllTextAsync(statePath)
                            : """{"status":"offline"}""";
                        if (json != previous)
                        {
                            advice = Recommend(json, model);
                            previous = json;
                        }
                        await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(advice));
                        break;
                    default:
                        response.StatusCode = 404;
                        break;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                response.StatusCode = 503;
            }
        }
    }

    static string EnvValue(string name) =>
        Environment.GetEnvironmentVariable(name) ?? throw new ArgumentException($"Set {name}");

    static string Recommend(string json, OnnxModel model)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("status").GetString() != "play") return json;

        var state = root.GetProperty("s");
        var labels = root.GetProperty("labels");
        var features = new Featurizer.Sample();
        int count = labels.GetArrayLength();
        if (count == 0 || count > Featurizer.Cands || state.GetProperty("v").GetInt32() != Encoder.SchemaVersion ||
            count != state.GetProperty("cands").GetArrayLength() || !Featurizer.Fill(state, features))
            return """{"status":"unsupported"}""";

        var logits = model.Run(features).Logits;
        int best = 0;
        for (int i = 1; i < count; i++)
            if (logits[i] > logits[best]) best = i;

        return JsonSerializer.Serialize(new { status = "play", action = labels[best], view = root.GetProperty("view") });
    }
}
