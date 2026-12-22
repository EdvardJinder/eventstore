using EventStoreCore.Abstractions;
using EventStoreCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EventStoreCore.Tests;

public sealed class EntityOutboxRegressionTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ServiceCollection Services()
    {
        var services = new ServiceCollection();
        services.AddDbContext<Billing>(options => options.UseNpgsql(postgres.ConnectionString));
        return services;
    }

    private static void Invoices(IEntityOutboxBuilder builder)
    {
        builder.AddEvent<Processed>("invoice_processed_v1");
        builder.For<Invoice>().On(on => on.Modified(change =>
            change.Original(i => i.State) == "reading" && change.Entity.State == "review"
                ? new Processed(change.Entity.Id) : null));
    }

    private static void Reports(IEntityOutboxBuilder builder)
    {
        builder.AddEvent<Generated>("report_generated_v1");
        builder.For<Report>().On(on => on.Added(change => new Generated(change.Entity.Id)));
    }

    private static async Task Save(DbContext db, bool useAsync)
    {
        if (useAsync)
            await db.SaveChangesAsync(Token);
        else
            db.SaveChanges();
    }

    [Theory]
    [InlineData(true, "duplicate", false)]
    [InlineData(false, "duplicate", false)]
    [InlineData(true, "review", false)]
    [InlineData(false, "review", false)]
    [InlineData(true, "duplicate", true)]
    [InlineData(false, "review", true)]
    public async Task Unique_violation_only_discards_generated_messages(bool useAsync, string retryState, bool inline)
    {
        var services = Services();
        if (inline)
        {
            services.AddInlineEventHandlers<Billing>(handlers => handlers.Add<InvoiceHandler, Processed>());
        }

        services.AddEntityOutbox<Billing>(Invoices);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Billing>();
        await db.Database.EnsureCreatedAsync(Token);
        var invoice = new Invoice();
        var fingerprint = Guid.NewGuid().ToString();
        db.AddRange(invoice, new Invoice { Fingerprint = fingerprint });
        await Save(db, useAsync);

        invoice.State = "review";
        invoice.Fingerprint = fingerprint;
        var manual = new DbOutboxMessage
        {
            EventId = Guid.NewGuid(), Type = "manual", TypeName = "manual", Data = "{}",
            SourceEntityType = "manual", SourceEntityKey = $"{{\"Id\":\"{invoice.Id}\"}}"
        };
        db.Add(manual);
        var originalBehavior = db.Database.AutoTransactionBehavior;
        var error = await Assert.ThrowsAsync<DbUpdateException>(() => Save(db, useAsync));
        Assert.Equal("23505", Assert.IsType<PostgresException>(error.InnerException).SqlState);
        Assert.Equal(originalBehavior, db.Database.AutoTransactionBehavior);
        Assert.Same(manual, Assert.Single(db.ChangeTracker.Entries<DbOutboxMessage>()).Entity);
        Assert.Equal(EntityState.Added, db.Entry(manual).State);
        Assert.Equal(EntityState.Modified, db.Entry(invoice).State);
        var messages = db.Set<DbOutboxMessage>().Where(m => m.SourceEntityKey == manual.SourceEntityKey);
        Assert.Empty(await messages.ToListAsync(Token));

        invoice.Fingerprint = null;
        invoice.State = retryState;
        await Save(db, useAsync);
        var types = await messages.OrderBy(m => m.TypeName).Select(m => m.TypeName).ToListAsync(Token);
        Assert.Equal(retryState == "review" ? ["invoice_processed_v1", "manual"] : ["manual"], types);
        if (inline)
        {
            Assert.Equal(retryState == "review" ? 2 : 1, scope.ServiceProvider.GetRequiredService<InvoiceHandler>().Calls);
        }
    }

    [Fact]
    public async Task Canceled_inline_handler_restores_transaction_behavior_and_allows_retry()
    {
        var services = Services();
        services.AddEntityOutbox<Billing>(Invoices);
        services.AddInlineEventHandlers<Billing>(handlers => handlers.Add<InvoiceHandler, Processed>());
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Billing>();
        await db.Database.EnsureCreatedAsync(Token);
        var invoice = new Invoice();
        db.Add(invoice);
        await db.SaveChangesAsync(Token);

        var handler = scope.ServiceProvider.GetRequiredService<InvoiceHandler>();
        var originalBehavior = db.Database.AutoTransactionBehavior;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        handler.Cancel = cancellation.Cancel;
        invoice.State = "review";
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.SaveChangesAsync(cancellation.Token));
        Assert.Equal(originalBehavior, db.Database.AutoTransactionBehavior);
        Assert.Empty(db.ChangeTracker.Entries<DbOutboxMessage>());

        handler.Cancel = null;
        await db.SaveChangesAsync(Token);
        Assert.Equal(2, handler.Calls);
        Assert.Single(db.Set<DbOutboxMessage>().Local);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Factory_exception_after_partial_capture_allows_retry(bool useAsync, bool registerStreamsFirst)
    {
        var services = Services();
        if (registerStreamsFirst)
        {
            services.AddEventStore(builder => builder.ExistingDbContext<Billing>());
        }

        var calls = 0;
        services.AddEntityOutbox<Billing>(builder => builder.For<Report>().On(on => on.Added(change =>
            ++calls == 2 ? throw new InvalidOperationException("factory") : new Generated(change.Entity.Id))));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Billing>();
        await db.Database.EnsureCreatedAsync(Token);
        db.AddRange(new Report(), new Report());
        var originalBehavior = db.Database.AutoTransactionBehavior;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Save(db, useAsync));
        Assert.Equal("factory", error.Message);
        Assert.Empty(db.ChangeTracker.Entries<DbOutboxMessage>());
        Assert.Equal(originalBehavior, db.Database.AutoTransactionBehavior);
        await Save(db, useAsync);
        Assert.Equal(4, calls);
        Assert.Equal(2, db.Set<DbOutboxMessage>().Local.Count);
        Assert.Equal(originalBehavior, db.Database.AutoTransactionBehavior);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concurrency_failure_discards_generated_messages(bool useAsync)
    {
        var services = Services();
        services.AddEntityOutbox<Billing>(Invoices);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Billing>();
        await db.Database.EnsureCreatedAsync(Token);
        var missing = new Invoice();
        db.Attach(missing);
        missing.State = "review";
        var originalBehavior = db.Database.AutoTransactionBehavior;

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => Save(db, useAsync));

        Assert.Empty(db.ChangeTracker.Entries<DbOutboxMessage>());
        Assert.Equal(EntityState.Modified, db.Entry(missing).State);
        Assert.Equal(originalBehavior, db.Database.AutoTransactionBehavior);
    }

    [Fact]
    public async Task Cancellation_after_capture_allows_retry()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var services = Services();
        var calls = 0;
        services.AddEntityOutbox<Billing>(builder => builder.For<Report>().On(on => on.Added(change =>
        {
            calls++;
            cancellation.Cancel();
            return new Generated(change.Entity.Id);
        })));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Billing>();
        await db.Database.EnsureCreatedAsync(Token);
        db.Add(new Report());
        var originalBehavior = db.Database.AutoTransactionBehavior;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => db.SaveChangesAsync(cancellation.Token));
        Assert.Empty(db.ChangeTracker.Entries<DbOutboxMessage>());
        Assert.Equal(originalBehavior, db.Database.AutoTransactionBehavior);
        await db.SaveChangesAsync(Token);
        Assert.Equal(2, calls);
        Assert.Single(db.Set<DbOutboxMessage>().Local);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Modules_capture_once_in_either_order_and_stay_context_specific(int order)
    {
        var services = Services();
        services.AddDbContext<Other>(options => options.UseNpgsql(postgres.ConnectionString));
        services.AddEntityOutbox<Other>(Reports);
        if (order == 0)
        {
            services.AddEntityOutbox<Billing>(builder => { Invoices(builder); Reports(builder); });
        }
        else
        {
            services.AddEntityOutbox<Billing>(order == 1 ? Invoices : Reports);
            services.AddEntityOutbox<Billing>(order == 1 ? Reports : Invoices);
        }

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Billing>();
        await db.Database.EnsureCreatedAsync(Token);
        async Task<string[]> Capture(DbContext context)
        {
            var invoice = new Invoice();
            context.Add(invoice);
            await context.SaveChangesAsync(Token);
            invoice.State = "review";
            context.Add(new Report());
            await context.SaveChangesAsync(Token);
            return context.Set<DbOutboxMessage>().Local.Select(m => m.TypeName).Order().ToArray();
        }

        Assert.Equal(["invoice_processed_v1", "report_generated_v1"], await Capture(db));
        Assert.Equal(["report_generated_v1"], await Capture(scope.ServiceProvider.GetRequiredService<Other>()));
    }

    [Fact]
    public void Conflicting_entity_registrations_identify_context_and_entity()
    {
        var services = Services();
        services.AddEntityOutbox<Billing>(Invoices);
        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddEntityOutbox<Billing>(builder => builder.For<Invoice>().TenantId(i => i.Id)));
        Assert.Contains(nameof(Invoice), error.Message);
        Assert.Contains(nameof(Billing), error.Message);
    }

    private abstract class OutboxContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            builder.UseEventStore();
            builder.UseEntityOutbox();
            builder.Entity<Invoice>().HasIndex(i => i.Fingerprint).IsUnique();
            builder.Entity<Report>();
        }
    }

    private sealed class Billing(DbContextOptions<Billing> options) : OutboxContext(options);
    private sealed class Other(DbContextOptions<Other> options) : OutboxContext(options);
    private sealed class Invoice
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public string State { get; set; } = "reading";
        public string? Fingerprint { get; set; }
    }

    private sealed class Report
    {
        public Guid Id { get; set; } = Guid.NewGuid();
    }

    private sealed record Processed(Guid Id);
    private sealed record Generated(Guid Id);

    private sealed class InvoiceHandler : IInlineEventHandler<Processed>
    {
        public int Calls { get; private set; }
        public Action? Cancel { get; set; }

        public Task Handle(IEventEnvelope<Processed> @event, CancellationToken ct)
        {
            Calls++;
            Cancel?.Invoke();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }
    }
}
