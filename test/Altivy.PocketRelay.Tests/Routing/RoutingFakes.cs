using Altivy.PocketRelay.Application.Channels;
using Altivy.PocketRelay.Application.Identity;
using Altivy.PocketRelay.Application.Security;
using Altivy.PocketRelay.Application.Sessions;
using Altivy.PocketRelay.Domain.Conversation;
using Altivy.PocketRelay.Domain.Interactions;
using Altivy.PocketRelay.Domain.Sessions;

namespace Altivy.PocketRelay.Tests.Routing;

/// <summary>Sessoes e vinculos em memoria, com a mesma semantica do SQLite.</summary>
internal sealed class InMemorySessionStore : ISessionStore
{
    private readonly Dictionary<string, AgentSession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Channel, string Conversation), ConversationBinding> _bindings = [];
    private readonly Dictionary<(string Channel, string Conversation, string Session), ConversationBinding> _follows = [];

    public IReadOnlyCollection<AgentSession> Sessions => _sessions.Values;

    public Task SaveAsync(AgentSession session, CancellationToken cancellationToken)
    {
        _sessions[session.Id] = session;
        return Task.CompletedTask;
    }

    public Task<AgentSession?> GetAsync(string id, CancellationToken cancellationToken) =>
        Task.FromResult(_sessions.GetValueOrDefault(id));

    public Task<AgentSession?> FindAsync(string idOrPrefix, CancellationToken cancellationToken)
    {
        var matches = _sessions.Values.Where(session => session.Id.StartsWith(idOrPrefix.ToLowerInvariant(), StringComparison.Ordinal)).Take(2).ToList();
        return Task.FromResult(idOrPrefix.Length >= 4 && matches.Count == 1 ? matches[0] : null);
    }

    public Task<IReadOnlyList<AgentSession>> ListAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<AgentSession>>([.. _sessions.Values.OrderByDescending(session => session.UpdatedAt)]);

    public Task BindAsync(ConversationBinding binding, CancellationToken cancellationToken)
    {
        if (!_sessions.ContainsKey(binding.SessionId))
            throw new InvalidOperationException("sessao inexistente");

        _bindings[(binding.Channel, binding.ConversationId)] = binding;
        _follows[(binding.Channel, binding.ConversationId, binding.SessionId)] = binding;
        return Task.CompletedTask;
    }

    public Task FollowAsync(ConversationBinding binding, CancellationToken cancellationToken)
    {
        _follows[(binding.Channel, binding.ConversationId, binding.SessionId)] = binding;
        return Task.CompletedTask;
    }

    public Task<ConversationBinding?> GetBindingAsync(string channel, string conversationId, CancellationToken cancellationToken) =>
        Task.FromResult(_bindings.GetValueOrDefault((channel, conversationId)));

    public Task<IReadOnlyList<ConversationBinding>> GetBindingsAsync(string sessionId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ConversationBinding>>([.. _follows.Values.Where(binding => binding.SessionId == sessionId)]);

    public Task<IReadOnlyList<string>> GetFollowedAsync(string channel, string conversationId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(
            [.. _follows.Values.Where(binding => binding.Channel == channel && binding.ConversationId == conversationId)
                .OrderByDescending(binding => binding.UpdatedAt).Select(binding => binding.SessionId)]);

    public Task<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken)
    {
        foreach (var key in _follows.Keys.Where(key => key.Session == sessionId).ToList())
            _ = _follows.Remove(key);

        foreach (var key in _bindings.Where(entry => entry.Value.SessionId == sessionId).Select(entry => entry.Key).ToList())
            _ = _bindings.Remove(key);

        return Task.FromResult(_sessions.Remove(sessionId));
    }
}

/// <summary>Canal que registra o que seria publicado.</summary>
internal sealed class RecordingChannel(string name = "teams") : IChannelConnector
{
    public List<(ConversationEvent Event, string Conversation)> Sent { get; } = [];

    public string Name { get; } = name;

    public string Type => "fake";

    public ChannelCapabilities Capabilities => ChannelCapabilities.Notifications | ChannelCapabilities.FreeText;

    public IEnumerable<string> Notices => Sent.Select(item => item.Event).OfType<RelayNotice>().Select(notice => notice.Text);

    public string LastNotice => Notices.Last();

    public Task<ChannelAskResult> AskAsync(PendingInteraction interaction, IssuedCorrelation correlation, Func<bool> isStillPending, CancellationToken cancellationToken) =>
        Task.FromResult(ChannelAskResult.Failed(InteractionOutcome.Unsupported));

    public Task<ChannelDelivery> SendAsync(ConversationEvent conversationEvent, string conversationId, CancellationToken cancellationToken)
    {
        Sent.Add((conversationEvent, conversationId));
        return Task.FromResult(ChannelDelivery.Delivered);
    }
}

/// <summary>Estado de canal em memoria.</summary>
internal sealed class InMemoryChannelState : IChannelStateStore
{
    public Dictionary<(string, string), string> Values { get; } = [];

    public Task<string?> GetStateAsync(string channel, string key, CancellationToken cancellationToken) =>
        Task.FromResult(Values.GetValueOrDefault((channel, key)));

    public Task SetStateAsync(string channel, string key, string value, CancellationToken cancellationToken)
    {
        Values[(channel, key)] = value;
        return Task.CompletedTask;
    }

    public Task DeleteStateAsync(string channel, string key, CancellationToken cancellationToken)
    {
        _ = Values.Remove((channel, key));
        return Task.CompletedTask;
    }
}

/// <summary>Identidades pareadas em memoria.</summary>
internal sealed class InMemoryIdentityStore : IIdentityStore
{
    public List<PairedIdentity> Items { get; } = [];

    public Task<IReadOnlyList<PairedIdentity>> ListIdentitiesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PairedIdentity>>([.. Items]);

    public Task AddIdentityAsync(PairedIdentity identity, CancellationToken cancellationToken)
    {
        _ = Items.RemoveAll(item => item.Identity == identity.Identity);
        Items.Add(identity);
        return Task.CompletedTask;
    }

    public Task<bool> RemoveIdentityAsync(ChannelIdentity identity, CancellationToken cancellationToken) =>
        Task.FromResult(Items.RemoveAll(item => item.Identity == identity) > 0);
}

