using System.Text.Json;
using BuildingBlock.Domain.EntitiesHelper;
using BuildingBlock.Domain.Results;

namespace Wasla.Domain.Subscriptions;

public enum PracticeAddOnRequestStatus { PendingPayment = 1, Confirmed = 2, Rejected = 3, Cancelled = 4 }

public sealed record PracticeAddOnQuote(Guid DoctorId, Guid PracticeId, Guid AllocationId, Guid SubscriptionId,
    string AllocationVersion, string SubscriptionVersion, DateTime EndsAtUtc, int RemainingBillableDays,
    IReadOnlyList<PracticeAddOnTerms> Modules, decimal AppliedCredit = 0)
{
    public decimal AmountPayable => Modules.Sum(m => m.AcceptedAmount);
}

public sealed class PracticeAddOnRequest : AggregateRoot<Guid>
{
    private PracticeAddOnRequest() { }

    public PracticeAddOnRequest(PracticeAddOnQuote quote, Guid requester, DateTime now)
    {
        Id = Guid.NewGuid();
        DoctorId = quote.DoctorId;
        PracticeId = quote.PracticeId;
        AllocationId = quote.AllocationId;
        SubscriptionId = quote.SubscriptionId;
        RequestedBy = requester;
        CreatedOnUtc = now;
        SubmittedQuoteJson = JsonSerializer.Serialize(quote);
    }

    public Guid DoctorId { get; private set; }
    public Guid PracticeId { get; private set; }
    public Guid AllocationId { get; private set; }
    public Guid SubscriptionId { get; private set; }
    public Guid RequestedBy { get; private set; }
    public DateTime CreatedOnUtc { get; private set; }
    public PracticeAddOnRequestStatus Status { get; private set; } = PracticeAddOnRequestStatus.PendingPayment;
    public string SubmittedQuoteJson { get; private set; } = "";
    public string? RevisedQuoteJson { get; private set; }
    public DateTime? RevisedOnUtc { get; private set; }
    public string? ConfirmedQuoteJson { get; private set; }
    public DateTime? ReviewedOnUtc { get; private set; }
    public Guid? ReviewedBy { get; private set; }
    public string? Reason { get; private set; }
    public byte[] RowVersion { get; private set; } = [];
    public PracticeAddOnQuote SubmittedQuote => JsonSerializer.Deserialize<PracticeAddOnQuote>(SubmittedQuoteJson)!;
    public PracticeAddOnQuote AcceptedQuote => RevisedQuoteJson is null ? SubmittedQuote : JsonSerializer.Deserialize<PracticeAddOnQuote>(RevisedQuoteJson)!;
    public PracticeAddOnQuote? ConfirmedQuote => ConfirmedQuoteJson is null ? null : JsonSerializer.Deserialize<PracticeAddOnQuote>(ConfirmedQuoteJson);

    public Result AcceptRevision(PracticeAddOnQuote quote, DateTime now)
    {
        if (Status != PracticeAddOnRequestStatus.PendingPayment)
            return Result.Fail(SubscriptionErrors.Conflict("AddOnRequestAlreadyProcessed"));
        if (quote.AllocationId != AllocationId || quote.SubscriptionId != SubscriptionId || quote.PracticeId != PracticeId || quote.DoctorId != DoctorId ||
            !quote.Modules.Select(m => m.Code).SequenceEqual(SubmittedQuote.Modules.Select(m => m.Code)))
            return Result.Fail(SubscriptionErrors.Conflict("AddOnQuoteChanged"));
        RevisedQuoteJson = JsonSerializer.Serialize(quote);
        RevisedOnUtc = now;
        return Result.Ok();
    }

    public Result Review(PracticeAddOnRequestStatus status, Guid actor, DateTime now, string? reason = null, PracticeAddOnQuote? quote = null)
    {
        if (Status != PracticeAddOnRequestStatus.PendingPayment)
            return Result.Fail(SubscriptionErrors.Conflict("AddOnRequestAlreadyProcessed"));
        if (status == PracticeAddOnRequestStatus.PendingPayment || !Enum.IsDefined(status) || actor == Guid.Empty || now < CreatedOnUtc ||
            status == PracticeAddOnRequestStatus.Rejected && string.IsNullOrWhiteSpace(reason) ||
            (status == PracticeAddOnRequestStatus.Confirmed) != (quote is not null) ||
            quote is not null && (quote.AllocationId != AllocationId || quote.SubscriptionId != SubscriptionId || quote.PracticeId != PracticeId || quote.DoctorId != DoctorId))
            return Result.Fail(SubscriptionErrors.Invalid("InvalidAddOnRequestTransition"));

        Status = status;
        ReviewedBy = actor;
        ReviewedOnUtc = now;
        Reason = reason;
        ConfirmedQuoteJson = quote is null ? null : JsonSerializer.Serialize(quote);
        return Result.Ok();
    }
}
