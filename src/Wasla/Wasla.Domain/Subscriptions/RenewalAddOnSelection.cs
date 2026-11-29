namespace Wasla.Domain.Subscriptions;

public sealed record RenewalAddOnSelection(Guid PracticeId, IReadOnlyList<string> Codes);
