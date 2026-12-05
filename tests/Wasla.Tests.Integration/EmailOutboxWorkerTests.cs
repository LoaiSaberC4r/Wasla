using BuildingBlock.Application.Email;
using BuildingBlock.Application.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Email;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Email;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Options;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;
using static Wasla.Tests.Integration.Phase13ApiFixture;

namespace Wasla.Tests.Integration;

public sealed class EmailOutboxWorkerTests
{
    [Fact, Trait("Category", "SQLServerConcurrency")]
    public async Task Enabled_background_worker_processes_one_durable_message_and_duplicate_key_does_not_resend()
    {
        await using var f = await CreateAsync(true); string? connection = null;
        await f.WithDbAsync(db => { connection = db.Database.GetConnectionString(); return Task.CompletedTask; });
        var recorder = new SyntheticSender(); var options = Options.Create(new EmailOutboxOptions { Enabled = true, PollingIntervalSeconds = 1, BatchSize = 1 });
        var services = new ServiceCollection(); services.AddLogging(); services.AddSingleton(options); services.AddSingleton<IDateTimeProvider>(f.Clock); services.AddSingleton<IEmailSender>(recorder);
        services.AddScoped(_ => new WaslaDbContext(new DbContextOptionsBuilder<WaslaDbContext>().UseSqlServer(connection).Options));
        services.AddScoped<EmailOutbox>(); services.AddScoped(p => new EmailOutboxProcessor(p.GetRequiredService<WaslaDbContext>(), recorder, f.Clock, options, NullLogger<EmailOutboxProcessor>.Instance));
        var workerType = typeof(EmailOutboxProcessor).Assembly.GetType("Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Email.EmailOutboxBackgroundService")!;
        services.AddSingleton(p => (IHostedService)ActivatorUtilities.CreateInstance(p, workerType));
        await using var provider = services.BuildServiceProvider();
        async Task Queue()
        {
            await using var scope = provider.CreateAsyncScope(); var outbox = scope.ServiceProvider.GetRequiredService<EmailOutbox>();
            await outbox.QueueAsync(new QueueEmailMessage("synthetic-worker-once", "synthetic@example.test", "Synthetic worker test", "<p>Synthetic text only.</p>"));
            await scope.ServiceProvider.GetRequiredService<WaslaDbContext>().SaveChangesAsync();
        }
        await Queue(); var worker = provider.GetRequiredService<IHostedService>(); await worker.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await recorder.Sent.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (true)
            {
                await using var scope = provider.CreateAsyncScope();
                if (await scope.ServiceProvider.GetRequiredService<WaslaDbContext>().EmailOutboxMessages.AnyAsync(m => m.Status == EmailOutboxStatus.Sent, TestContext.Current.CancellationToken)) break;
                Assert.True(DateTime.UtcNow < deadline, "Worker did not durably acknowledge the synthetic send.");
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
        }
        finally { await worker.StopAsync(TestContext.Current.CancellationToken); }
        await Queue();
        await using var check = provider.CreateAsyncScope();
        Assert.Equal(0, await check.ServiceProvider.GetRequiredService<EmailOutboxProcessor>().ProcessBatchAsync(TestContext.Current.CancellationToken));
        var row = Assert.Single(await check.ServiceProvider.GetRequiredService<WaslaDbContext>().EmailOutboxMessages.ToArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal(EmailOutboxStatus.Sent, row.Status); Assert.Equal(1, recorder.Count); Assert.Equal(1, row.AttemptCount);
    }
    [Fact, Trait("Category", "SQLServerConcurrency")]
    public async Task Parallel_delivery_uses_two_slots_and_distinct_durable_claims()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var fixture = await CreateAsync(true);
        string? connection = null;
        await fixture.WithDbAsync(db =>
        {
            connection = db.Database.GetConnectionString();
            return Task.CompletedTask;
        });
        var recorder = new TwoSlotSender();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IEmailSender>(recorder);
        services.AddSingleton<IDateTimeProvider>(fixture.Clock);
        services.AddSingleton(Options.Create(new EmailOutboxOptions { BatchSize = 4, MaximumConcurrentDeliveries = 2 }));
        services.AddDbContext<WaslaDbContext>(builder => builder.UseSqlServer(connection));
        services.AddScoped<EmailOutbox>();
        services.AddScoped<EmailOutboxProcessor>();

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WaslaDbContext>();
        var keys = Enumerable.Range(1, 4).Select(index => $"synthetic-parallel-{index}").ToArray();
        await scope.ServiceProvider.GetRequiredService<EmailOutbox>().QueueManyAsync(keys
            .Select(key => new QueueEmailMessage(key, "synthetic@example.test", key, "<p>Synthetic</p>")).ToArray(), ct);
        await db.SaveChangesAsync(ct);

        var processor = scope.ServiceProvider.GetRequiredService<EmailOutboxProcessor>();
        var running = processor.ProcessBatchAsync(ct);
        try
        {
            await recorder.TwoActive.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            Assert.Equal(2, await db.EmailOutboxMessages.CountAsync(m =>
                keys.Contains(m.IdempotencyKey) && m.Status == EmailOutboxStatus.Processing, ct));
            Assert.Equal(2, await db.EmailOutboxMessages.Where(m =>
                    keys.Contains(m.IdempotencyKey) && m.Status == EmailOutboxStatus.Processing)
                .Select(m => m.ProcessingToken).Distinct().CountAsync(ct));
        }
        finally { recorder.Release.TrySetResult(); }

        Assert.Equal(4, await running);
        Assert.Equal(keys, recorder.Subjects.Order());
        Assert.Equal(4, await db.EmailOutboxMessages.CountAsync(m =>
            keys.Contains(m.IdempotencyKey) && m.Status == EmailOutboxStatus.Sent && m.AttemptCount == 1, ct));
        Assert.Equal(0, await processor.ProcessBatchAsync(ct));
    }

    private sealed class TwoSlotSender : IEmailSender
    {
        private int _active;
        public TaskCompletionSource TwoActive { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Collections.Concurrent.ConcurrentBag<string> Subjects { get; } = [];

        public async Task SendAsync(EmailMessage message, CancellationToken ct)
        {
            Subjects.Add(message.Subject);
            if (Interlocked.Increment(ref _active) == 2) TwoActive.TrySetResult();
            try { await Release.Task.WaitAsync(ct); }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

    private sealed class SyntheticSender : IEmailSender
    {
        internal int Count; internal TaskCompletionSource Sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task SendAsync(EmailMessage message, CancellationToken ct = default) { Interlocked.Increment(ref Count); Sent.TrySetResult(); return Task.CompletedTask; }
    }
}
