namespace Wasla.Application.Email;

public interface IEmailOutbox
{
    Task QueueAsync(QueueEmailMessage message, CancellationToken cancellationToken = default);

    async Task QueueManyAsync(IReadOnlyCollection<QueueEmailMessage> messages, CancellationToken cancellationToken = default)
    {
        foreach (var item in messages)
            await QueueAsync(item, cancellationToken);
    }
    Task SuppressPaidRemindersAsync(Guid periodId, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
