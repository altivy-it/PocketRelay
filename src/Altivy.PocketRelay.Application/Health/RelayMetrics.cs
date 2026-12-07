using System.Collections.Concurrent;

namespace Altivy.PocketRelay.Application.Health;

/// <summary>Valor de um contador com os seus rótulos (todos de baixa cardinalidade e sem conteúdo).</summary>
/// <param name="Name">Nome no formato Prometheus, sem o sufixo <c>_total</c> (ex.: <c>pocketrelay_turns</c>).</param>
/// <param name="Labels">Rótulos em ordem de nome.</param>
/// <param name="Value">Contagem desde o início do Relay.</param>
internal sealed record MetricSample(string Name, IReadOnlyList<KeyValuePair<string, string>> Labels, long Value);

/// <summary>
/// Contadores de operação (S7-02): quantas mensagens, turnos, pedidos, entregas e falhas desde o
/// início do Relay. Os rótulos só levam nomes de canal, agente, tipo e resultado; nunca texto,
/// identidade, id de sessão, URL ou token. Ficam em memória e o worker de saúde os grava no
/// <c>health.json</c>, de onde o <c>--metrics</c> os lê.
/// </summary>
internal sealed class RelayMetrics
{
    public const string Messages = "pocketrelay_channel_messages";
    public const string Turns = "pocketrelay_turns";
    public const string AgentErrors = "pocketrelay_agent_errors";
    public const string Requests = "pocketrelay_requests";
    public const string Deliveries = "pocketrelay_channel_deliveries";
    public const string ComponentFailures = "pocketrelay_component_failures";

    /// <summary>Descrição de cada contador, para o <c># HELP</c> do <c>--metrics</c>.</summary>
    public static IReadOnlyDictionary<string, string> Descriptions { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Messages] = "Mensagens recebidas dos canais, por resultado (forwarded, command, unauthorized, failed).",
        [Turns] = "Turnos concluidos pelos agentes.",
        [AgentErrors] = "Falhas de agente mostradas ao usuario.",
        [Requests] = "Pedidos de permissao e perguntas finalizados, por resultado.",
        [Deliveries] = "Entregas de eventos aos canais, por resultado.",
        [ComponentFailures] = "Vezes que um componente deixou de estar saudavel (Teams, Agent Host, hooks, banco).",
    };

    private readonly ConcurrentDictionary<string, Counter> _counters = new(StringComparer.Ordinal);

    /// <summary>Mensagem recebida de um canal (<c>forwarded</c>, <c>command</c>, <c>unauthorized</c>, <c>failed</c>).</summary>
    public void Message(string channel, string result) => Increment(Messages, Label("channel", channel), Label("result", result));

    /// <summary>Evento entregue (ou não) a um canal.</summary>
    public void Delivery(string channel, string result) => Increment(Deliveries, Label("channel", channel), Label("result", result));

    public void Turn(string agent) => Increment(Turns, Label("agent", agent));

    public void AgentError(string agent) => Increment(AgentErrors, Label("agent", agent));

    public void Request(string kind, string source, string outcome) =>
        Increment(Requests, Label("kind", kind), Label("outcome", outcome), Label("source", source));

    /// <summary>Componente que deixou de estar saudável, pelo tipo (sem o id da sessão).</summary>
    public void ComponentFailed(string component) => Increment(ComponentFailures, Label("component", component.Split(':')[0]));

    internal void Increment(string name, params KeyValuePair<string, string>[] labels)
    {
        var sorted = labels.OrderBy(label => label.Key, StringComparer.Ordinal).Select(label => KeyValuePair.Create(label.Key, Clean(label.Value))).ToArray();
        var key = string.Join('\u001f', sorted.Select(label => $"{label.Key}={label.Value}").Prepend(name));
        var counter = _counters.GetOrAdd(key, _ => new Counter(name, sorted));
        _ = Interlocked.Increment(ref counter.Value);
    }

    /// <summary>Valores atuais, em ordem de nome e rótulos.</summary>
    public IReadOnlyList<MetricSample> Snapshot() =>
    [
        .. _counters.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new MetricSample(pair.Value.Name, pair.Value.Labels, Interlocked.Read(ref pair.Value.Value))),
    ];

    /// <summary>Cada contador numa linha (<c>nome rótulo=valor ... contagem</c>), para testes e diagnóstico.</summary>
    public IReadOnlyList<string> Lines() =>
        [.. Snapshot().Select(sample => string.Join(' ', sample.Labels.Select(label => $"{label.Key}={label.Value}").Prepend(sample.Name).Append($"{sample.Value}")))];

    private static KeyValuePair<string, string> Label(string key, string value) => KeyValuePair.Create(key, value);

    /// <summary>Rótulo curto e seguro: só letras, números, hífen, ponto e sublinhado.</summary>
    private static string Clean(string value)
    {
        var clean = new string([.. value.Take(64).Select(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' ? character : '_')]);
        return clean.Length == 0 ? "none" : clean;
    }

    private sealed class Counter(string name, IReadOnlyList<KeyValuePair<string, string>> labels)
    {
        public string Name { get; } = name;

        public IReadOnlyList<KeyValuePair<string, string>> Labels { get; } = labels;

#pragma warning disable SA1401 // Interlocked exige um campo.
        public long Value;
#pragma warning restore SA1401
    }
}
