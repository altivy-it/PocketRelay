using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Altivy.PocketRelay.Tests.EndToEnd;

/// <summary>
/// Teams Workflow simulado na camada HTTP: o POST do trigger devolve <c>202 + Location</c> e o
/// acompanhamento devolve o corpo da acao Response (<c>{responder, data}</c>) produzido pelo teste.
/// </summary>
internal sealed class FakeTeamsWorkflow : HttpMessageHandler
{
    public const string TriggerHost = "workflow.example.test";
    public const string TriggerUrl = $"https://{TriggerHost}/workflows/trigger?sig=secret";

    private readonly ConcurrentQueue<JsonObject> _cards = new();
    private readonly ConcurrentQueue<string?> _authorizations = new();
    private int _polls;

    /// <summary>Simula a pessoa respondendo ao cartao; <see langword="null"/> mantem a execucao em andamento.</summary>
    public Func<JsonObject, JsonObject?> Respond { get; set; } = _ => null;

    public IReadOnlyList<JsonObject> Cards => [.. _cards];

    public IReadOnlyList<string?> Authorizations => [.. _authorizations];

    public int Polls => Volatile.Read(ref _polls);

    /// <summary>Corpo da acao Response do Workflow para o clique em <paramref name="decision"/>.</summary>
    public static JsonObject Submit(JsonObject payload, string decision, string objectId, string tenantId, JsonObject? inputs = null)
    {
        var data = payload["attachments"]![0]!["content"]!["actions"]!.AsArray()
            .Select(action => action!["data"]!.AsObject())
            .Single(item => item["decision"]!.GetValue<string>() == decision)
            .DeepClone().AsObject();

        foreach (var (key, value) in inputs ?? [])
            data[key] = value?.DeepClone();

        return new JsonObject
        {
            ["responder"] = new JsonObject { ["objectId"] = objectId, ["tenantId"] = tenantId },
            ["data"] = data,
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post && request.RequestUri!.ToString() == TriggerUrl)
        {
            var payload = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            _authorizations.Enqueue(request.Headers.Authorization?.ToString());
            _cards.Enqueue(payload);
            var response = new HttpResponseMessage(HttpStatusCode.Accepted);
            response.Headers.Location = new Uri($"https://{TriggerHost}/runs/{_cards.Count}/response");
            return response;
        }

        if (request.Method == HttpMethod.Get && request.RequestUri!.Host == TriggerHost)
        {
            _ = Interlocked.Increment(ref _polls);
            var run = int.Parse(request.RequestUri.Segments[2].TrimEnd('/'), System.Globalization.CultureInfo.InvariantCulture);
            // Como no Workflow real: o Location de um trigger autenticado exige o mesmo bearer do POST.
            var expectedAuthorization = _authorizations.ElementAt(run - 1);
            if (expectedAuthorization is not null && request.Headers.Authorization?.ToString() != expectedAuthorization)
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);

            var body = Respond(_cards.ElementAt(run - 1));
            return body is null
                ? new HttpResponseMessage(HttpStatusCode.Accepted)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}
