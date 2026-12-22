using ChatBranch.Data.Audit;
using ChatBranch.Domain;

namespace ChatBranch.Data.Channels;

/// <summary>
/// Which PROGRAM sent an outbound message — several apps may share one number (a head
/// office's WhatsApp used by its branches' own systems), and the chat has to say whose
/// message it was. <c>Audit/AuditStampInterceptor</c> stamps every new outbound row (and
/// every queued job, so a paced send still knows where it came from) from here:
/// the job being delivered, else the ambient request.
/// </summary>
public sealed record MessageOrigin(string Via, string Name)
{
    /// <summary>The job payload keys that carry the origin across the queue.</summary>
    public const string ViaKey = "origin", NameKey = "origin_name";

    private const int MaxName = 120;

    /// <summary>A job no program queued: whoever ticks the queue is not its sender either.</summary>
    private static readonly MessageOrigin None = new("", "");

    private static readonly AsyncLocal<MessageOrigin?> Slot = new();

    /// <summary>The origin of work running now, or null when no program is behind it.</summary>
    public static MessageOrigin? Current => Slot.Value is { } set
        ? set == None ? null : set
        : (AuditContext.Current is { } ctx
                       && ctx.Source is AuditSources.Api or AuditSources.Mcp or AuditSources.Assistant
            ? new MessageOrigin(ctx.Source, Clip(ctx.ClientName))
            : null);

    /// <summary>Deliver a queued job as its origin; restores the previous one on dispose.</summary>
    public static IDisposable Deliver(AppDbContext db, OutboundJob job)
    {
        var previous = Slot.Value;
        try { Slot.Value = OfJob(db, job) ?? None; }
        catch { Slot.Value = None; }   // provenance never stops a send
        return new Restore(previous);
    }

    private static MessageOrigin? OfJob(AppDbContext db, OutboundJob job)
    {
        var via = Ai.AiGate.Str(job.Payload, ViaKey, "");
        if (via.Length > 0) return new MessageOrigin(via, Ai.AiGate.Str(job.Payload, NameKey, ""));
        if (job.FlowRunId is not int run) return null;
        var journey = db.FlowRuns.Where(r => r.Id == run)
            .Join(db.Workflows, r => r.WorkflowId, w => w.Id, (_, w) => w.Name).FirstOrDefault();
        return new MessageOrigin(AuditSources.Flow, Clip(journey));
    }

    /// <summary>Fill the blanks of a new outbound message. The AI's own words and a person's reply from the phone are not a program's.</summary>
    internal static void Stamp(Message m)
    {
        if (m.Origin.Length > 0 || m.Direction != MessageDirection.Out
            || m.Source is not (MessageSource.Agent or MessageSource.System)
            || (m.Private && m.Source == MessageSource.System)   // our own housekeeping notes
            || Current is not { } origin) return;
        m.Origin = origin.Via;
        m.OriginName = origin.Name;
    }

    /// <summary>Fill the blanks of a new queued job (a journey's own jobs name their run instead).</summary>
    internal static void Stamp(OutboundJob job)
    {
        if (job.FlowRunId != null || job.Payload.ContainsKey(ViaKey) || Current is not { } origin) return;
        job.Payload = new Dictionary<string, object?>(job.Payload)
        {
            [ViaKey] = origin.Via,
            [NameKey] = origin.Name,
        };
    }

    private static string Clip(string? name)
    {
        var n = (name ?? "").Trim();
        return n.Length > MaxName ? n[..MaxName] : n;
    }

    private sealed class Restore : IDisposable
    {
        private readonly MessageOrigin? _previous;
        public Restore(MessageOrigin? previous) => _previous = previous;
        public void Dispose() => Slot.Value = _previous;
    }
}
