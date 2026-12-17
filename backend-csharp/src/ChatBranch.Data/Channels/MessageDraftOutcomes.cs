using System.Text.RegularExpressions;
using ChatBranch.Data.Ai;
using ChatBranch.Data.Audit;
using ChatBranch.Domain;
using Microsoft.EntityFrameworkCore;

namespace ChatBranch.Data.Channels;

/// <summary>
/// Closes the loop between an approved <see cref="MessageDraft"/> and the outbound job that
/// carries it: when the queue finishes the job (sent, failed or cancelled), the draft
/// takes the outcome. Called by <see cref="Flows.QueueService"/> just before it saves the
/// job's own final state, so the two are written together.
///
/// The truth wins over the job's label: a job the queue calls "sent" whose message the
/// provider refused, or which went to the sandbox because no account is set up, leaves
/// the draft FAILED with the reason — a person must never read "sent" for a message that
/// never left the building.
/// </summary>
public static class MessageDraftOutcomes
{
    /// <summary>The payload key an approved draft's job carries.</summary>
    public const string PayloadKey = "message_draft_id";

    /// <summary>What a job queued before drafts covered every channel carries.</summary>
    public const string LegacyPayloadKey = "email_draft_id";

    private static readonly Regex FailedPrefix = new(@"^\[send failed: (?<why>[^\]]*)\]", RegexOptions.Compiled);

    /// <summary>
    /// Settle the draft a finished job carried (if any). Never throws and never saves:
    /// the queue's own save commits it.
    /// </summary>
    public static void Settle(AppDbContext db, OutboundJob job, string jobStatus, int? messageId, string error)
    {
        try
        {
            if ((AiGate.Num(job.Payload, PayloadKey) ?? AiGate.Num(job.Payload, LegacyPayloadKey)) is not double raw) return;
            var id = (int)raw;
            var draft = db.MessageDrafts.FirstOrDefault(d => d.Id == id && d.JobId == job.Id);
            if (draft == null || draft.Status != MessageDraftStatus.Queued) return;
            var now = DateTime.UtcNow;
            draft.UpdatedAt = now;

            if (jobStatus == JobStatus.Sent)
            {
                var msg = messageId is int mid
                    ? db.Messages.AsNoTracking().Where(m => m.Id == mid)
                        .Select(m => new { m.Status, m.Error, m.Text, m.ThreadId }).FirstOrDefault()
                    : null;
                draft.MessageId = messageId;
                if (msg != null) draft.ThreadId = msg.ThreadId;
                if (msg?.Status == "failed")
                {
                    draft.Status = MessageDraftStatus.Failed;
                    draft.Error = Reason(msg.Error, msg.Text, "The channel refused it.");
                }
                else if (msg?.Status == "sandbox")
                {
                    draft.Status = MessageDraftStatus.Failed;
                    draft.Error = "Nothing was sent: no account is set up to send from on this channel, so "
                                  + "ChatBranch only stored it (sandbox). Connect one on Channels, then send it again.";
                }
                else
                {
                    draft.Status = MessageDraftStatus.Sent;
                    draft.Error = "";
                    draft.SentAt = now;
                }
            }
            else if (jobStatus == JobStatus.Failed)
            {
                draft.Status = MessageDraftStatus.Failed;
                draft.Error = string.IsNullOrWhiteSpace(error) ? "The send failed." : AuditTrail.Cap(error, 500);
            }
            else
            {
                // cancelled (or held): it never went out, so it is a draft again
                draft.Status = MessageDraftStatus.Draft;
                draft.Error = "";
                draft.JobId = null;
            }

            AuditTrail.Add(db, draft.Status switch
                {
                    MessageDraftStatus.Sent => "message_draft.sent",
                    MessageDraftStatus.Failed => "message_draft.failed",
                    _ => "message_draft.unqueued",
                },
                $"message_draft:{draft.Id}",
                draft.Status == MessageDraftStatus.Sent
                    ? $"{draft.Channel} to {draft.ToAddress}: {Summary(draft)}"
                    : $"{draft.Channel} to {draft.ToAddress}: {draft.Error}",
                actor: "queue", source: AuditSources.System, entityId: draft.EntityId);
        }
        catch { /* bookkeeping never costs a send */ }
    }

    /// <summary>A short line about what a draft says: the subject for an email, else the
    /// start of its text (or its template's name).</summary>
    public static string Summary(MessageDraft d)
    {
        if (d.Subject.Length > 0) return d.Subject;
        var text = d.Body.Replace('\n', ' ').Trim();
        if (text.Length == 0 && d.Template.Length > 0) return "(template)";
        return text.Length > 80 ? text[..80] + "…" : text;
    }

    private static string Reason(string? error, string? text, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(error)) return AuditTrail.Cap(error, 500);
        var m = FailedPrefix.Match(text ?? "");
        return m.Success && m.Groups["why"].Value.Trim().Length > 0
            ? AuditTrail.Cap(m.Groups["why"].Value.Trim(), 500)
            : fallback;
    }
}
