using System.Text.Json;
using System.Text.Json.Serialization;
using Fund.Payouts;
using Lab;

const string usage = """
    Software Architecture Lab  /  .NET 10
      demo
      serve     [--port 5080] [--provider http://127.0.0.1:5081] [--policy scheduled]
      provider  [--port 5081] [--data DIRECTORY]
      run       --design NAME --file FILE.jsonl [--data DIRECTORY] [--provider URL] [--policy scheduled]
      bench     [--rounds 5] [--csv results/benchmark.csv]

    Designs: script, layered, hexagonal, modular, events
    Modular policies: immediate (default for a new fund), scheduled
    With no arguments, demo runs. Use '-' for standard input in place of a file.
    Each invocation uses temporary databases unless --data is specified.
    """;

var action = args.FirstOrDefault() ?? "demo";
if (action is "help" or "-h" or "--help")
{
    Console.WriteLine(usage);
    return 0;
}

DirectoryInfo? temp = null;
try
{
    string[] allowed = action switch
    {
        "demo" => [],
        "serve" => ["--port", "--provider", "--policy"],
        "provider" => ["--port", "--data"],
        "run" => ["--design", "--file", "--data", "--provider", "--policy"],
        "bench" => ["--rounds", "--csv"],
        _ => throw new ArgumentException(usage)
    };
    var options = new Dictionary<string, string>();
    for (int i = 1; i < args.Length; i += 2)
    {
        if (!allowed.Contains(args[i]) || i + 1 == args.Length || !options.TryAdd(args[i], args[i + 1]))
            throw new ArgumentException($"Check argument {args[i]}\n{usage}");
    }

    int Number(string key, int fallback, int max) =>
        !options.TryGetValue(key, out var value) ? fallback :
        int.TryParse(value, out var n) && n >= 1 && n <= max ? n :
        throw new ArgumentException($"{key} must be in 1..{max}");

    string Required(string key) => options.GetValueOrDefault(key)
        ?? throw new ArgumentException($"Missing {key}\n{usage}");

    var folder = options.GetValueOrDefault("--data")
        ?? (temp = Directory.CreateTempSubdirectory("fund-lab-")).FullName;
    using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(3)
    };
    IProvider? remote = null;
    if (options.TryGetValue("--provider", out var url))
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "http" ||
            uri.Host != "127.0.0.1" || uri.PathAndQuery != "/" || uri.UserInfo.Length != 0)
            throw new ArgumentException("Use a local provider at http://127.0.0.1:PORT");
        client.BaseAddress = uri;
        remote = new HttpProvider(client);
    }

    RetryPolicy? policy = options.TryGetValue("--policy", out var mode) ? Experiment.ParsePolicy(mode) : null;
    switch (action)
    {
        case "demo":
            await Experiments.Demo(folder);
            break;
        case "bench":
            Experiments.Benchmark(folder, options.GetValueOrDefault("--csv", "results/benchmark.csv"),
                Number("--rounds", 5, 100));
            break;
        case "run":
            var lab = new Experiment(Required("--design"), folder, remote, policy);
            var path = Required("--file");
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web)
            {
                Converters = { new JsonStringEnumConverter() },
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            };
            using (var input = path == "-" ? Console.In : File.OpenText(path))
            {
                while (await input.ReadLineAsync() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    var step = JsonSerializer.Deserialize<Step>(line, json) ?? throw new JsonException("Empty step");
                    Console.WriteLine(JsonSerializer.Serialize(await lab.Run(step), json));
                }
            }
            break;
        case "serve" or "provider":
            var isProvider = action == "provider";
            var port = Number("--port", isProvider ? 5081 : 5080, 65535);
            await Server.Run(folder, isProvider, port, remote, policy);
            break;
    }
    return 0;
}
catch (Exception error) when (error is ArgumentException or JsonException or IOException)
{
    Console.Error.WriteLine(error.Message);
    return 2;
}
finally
{
    temp?.Delete(recursive: true);
}
