namespace ChatBranch.Domain;

// MONTHLY PLAN SUBSCRIPTIONS (Data/Ai/PlanSubscriptions.cs): a company buys one of the
// organization's price books (Starter, Growth, Pro…) as a Stripe subscription. While the
// subscription is paid, the plan is ASSIGNED to the company (crm_aipricebookassignment),
// so the plan limits and the AI bill follow it with no extra wiring; when it ends, the
// assignment goes again. Stripe holds the card and charges every month; these tables only
// record what was bought, where it stands, and every invoice (the receipts).

/// <summary>The closed vocabulary of <see cref="PlanSubscription.Status"/>.</summary>
public static class PlanSubscriptionStatuses
{
    /// <summary>A Checkout Session was opened; nothing paid yet.</summary>
    public const string Created = "created";
    /// <summary>Paid and running: the plan is assigned to the company.</summary>
    public const string Active = "active";
    /// <summary>A renewal failed and Stripe is retrying: the plan stays assigned meanwhile.</summary>
    public const string PastDue = "past_due";
    /// <summary>Ended (cancelled, or the retries ran out): the plan was taken off the company.</summary>
    public const string Ended = "ended";
    /// <summary>The checkout expired, or was never paid.</summary>
    public const string Expired = "expired";
    /// <summary>Stripe refused to open the checkout.</summary>
    public const string Failed = "failed";

    public static readonly string[] All = { Created, Active, PastDue, Ended, Expired, Failed };

    /// <summary>The statuses in which the plan is (still) the company's.</summary>
    public static readonly string[] Running = { Active, PastDue };
}

/// <summary>One company's subscription to one plan (<c>crm_plansubscription</c>).</summary>
public class PlanSubscription
{
    public int Id { get; set; }
    /// <summary>Server-made id: the Checkout Session's client_reference_id and Idempotency-Key.</summary>
    public string Uuid { get; set; } = "";
    /// <summary>The company (top-level entity) the plan is for.</summary>
    public int EntityId { get; set; }
    /// <summary>The price book's slug (<see cref="AiPriceBook.Slug"/>).</summary>
    public string PlanSlug { get; set; } = "";
    public string PlanLabel { get; set; } = "";
    /// <summary>test | live — the Stripe mode when the checkout was opened.</summary>
    public string Mode { get; set; } = "test";
    /// <summary>What Stripe charges each month, in minor units (sen).</summary>
    public int AmountMinor { get; set; }
    public string Currency { get; set; } = "MYR";
    /// <summary><see cref="PlanSubscriptionStatuses"/>.</summary>
    public string Status { get; set; } = PlanSubscriptionStatuses.Created;
    /// <summary>Stripe's own status (active, past_due, unpaid, canceled, …) as last seen.</summary>
    public string StripeStatus { get; set; } = "";
    public string StatusDetail { get; set; } = "";
    public string SessionId { get; set; } = "";
    public string CheckoutUrl { get; set; } = "";
    public string CustomerId { get; set; } = "";
    public string SubscriptionId { get; set; } = "";
    /// <summary>True when the customer asked to stop at the end of the paid month.</summary>
    public bool CancelAtPeriodEnd { get; set; }
    /// <summary>When the paid month ends (the next renewal, or the end when cancelling).</summary>
    public DateTime? CurrentPeriodEnd { get; set; }
    /// <summary>The company's sign-up AI cap that activation lifted (restored when the plan ends).</summary>
    public double? LiftedAiCap { get; set; }
    /// <summary>The subscription this one replaces (a plan change): ended once this one is paid.</summary>
    public int? ReplacesId { get; set; }
    public int? CreatedByUserId { get; set; }
    public string CreatedBy { get; set; } = "";
    public string LastEventId { get; set; } = "";
    public DateTime? LastSyncedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
}

/// <summary>One Stripe invoice of a plan subscription — the receipt (<c>crm_planinvoice</c>).</summary>
public class PlanInvoice
{
    public int Id { get; set; }
    public int SubscriptionRowId { get; set; }
    public int EntityId { get; set; }
    /// <summary>in_…, unique.</summary>
    public string InvoiceId { get; set; } = "";
    /// <summary>Stripe's invoice number (ABCD-0001), when it has one.</summary>
    public string Number { get; set; } = "";
    /// <summary>paid | open | failed | void | uncollectible.</summary>
    public string Status { get; set; } = "";
    public int AmountMinor { get; set; }
    public string Currency { get; set; } = "MYR";
    /// <summary>Stripe's hosted page for this invoice / receipt.</summary>
    public string HostedUrl { get; set; } = "";
    public string PdfUrl { get; set; } = "";
    public DateTime? PeriodStart { get; set; }
    public DateTime? PeriodEnd { get; set; }
    public DateTime? PaidAt { get; set; }
    /// <summary>When the receipt email went out (null = not sent).</summary>
    public DateTime? ReceiptSentAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
