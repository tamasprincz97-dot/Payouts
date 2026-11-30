using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Npgsql;
using Payouts.Payments;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Xunit;

[assembly: AssemblyFixture(typeof(Payouts.Tests.PostgresFixture))]
[assembly: AssemblyFixture(typeof(Payouts.Tests.RabbitFixture))]

namespace Payouts.Tests;

// One container per run, started on first use so TransferTests need no Docker. Each test gets its own database.
public sealed class PostgresFixture : IAsyncLifetime
{
    // Build() checks for Docker, so it is lazy too.
    private readonly Lazy<Task<PostgreSqlContainer>> _started = new(async () =>
    {
        var container = new PostgreSqlBuilder("postgres:17.11-alpine").Build();
        await container.StartAsync();
        return container;
    });

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_started.IsValueCreated)
            await (await _started.Value).DisposeAsync();
    }

    public async Task<string> NewDatabaseAsync()
    {
        var container = await _started.Value;
        var ct = TestContext.Current.CancellationToken;
        var name = $"t_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(container.GetConnectionString());
        await connection.OpenAsync(ct);
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
        await create.ExecuteNonQueryAsync(ct);
        // No pooling: one idle pool per test database would exhaust max_connections.
        return new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = name, Pooling = false }.ConnectionString;
    }
}

// One broker per run; each test gets its own virtual host.
public sealed class RabbitFixture : IAsyncLifetime
{
    private readonly Lazy<Task<RabbitMqContainer>> _started = new(async () =>
    {
        var broker = new RabbitMqBuilder("rabbitmq:4.4-management-alpine").Build();
        await broker.StartAsync();
        return broker;
    });
    private RabbitMqContainer? _broker;

    // Valid once NewVirtualHostAsync has run.
    public string Host => _broker!.Hostname;
    public int Port => _broker!.GetMappedPublicPort(5672);
    public const string User = "rabbitmq";
    public const string Password = "rabbitmq";

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_started.IsValueCreated)
            await (await _started.Value).DisposeAsync();
    }

    public async Task<string> NewVirtualHostAsync()
    {
        _broker = await _started.Value;
        var vhost = $"v_{Guid.NewGuid():N}";
        var ct = TestContext.Current.CancellationToken;
        var add = await _broker.ExecAsync(["rabbitmqctl", "add_vhost", vhost], ct);
        var grant = await _broker.ExecAsync(["rabbitmqctl", "set_permissions", "-p", vhost, User, ".*", ".*", ".*"], ct);
        if (add.ExitCode != 0 || grant.ExitCode != 0)
            throw new InvalidOperationException($"vhost setup failed: {add.Stderr} {grant.Stderr}");
        return vhost;
    }
}

/// <summary>A provider that answers what the test scripted, then <see cref="Then"/>. Null is a call that fails with no answer.</summary>
public sealed class ScriptedProvider(params ProviderAnswer?[] answers) : IPaymentProvider
{
    private readonly ConcurrentQueue<ProviderAnswer?> _script = new(answers);

    public ConcurrentQueue<string> Calls { get; } = [];
    public ProviderAnswer? Then { get; set; }

    public Task<ProviderAnswer> SubmitAsync(Guid key, string beneficiary, decimal amount, CancellationToken ct) => AnswerAsync("Submit");
    public Task<ProviderAnswer> GetAsync(Guid key, CancellationToken ct) => AnswerAsync("Get");
    public Task<ProviderAnswer> CancelAsync(Guid key, CancellationToken ct) => AnswerAsync("Cancel");

    private Task<ProviderAnswer> AnswerAsync(string call)
    {
        Calls.Enqueue(call);
        return (_script.TryDequeue(out var next) ? next : Then) is { } answer
            ? Task.FromResult(answer)
            : Task.FromException<ProviderAnswer>(new TimeoutException("The provider did not answer."));
    }
}

/// <summary>
/// A provider on a real HTTP port. It keeps its own payments, so they outlive a Payments restart, and it carries
/// a submit out before it answers: a response the test replaces or drops is lost after the money moved.
/// </summary>
public sealed class HttpProvider : IAsyncDisposable
{
    private static readonly ProviderAnswer Cancelled = new(ProviderOutcome.Cancelled);
    private readonly ConcurrentDictionary<Guid, ProviderAnswer> _payments = new();
    private readonly WebApplication _app;
    private int _reference;

    public ConcurrentQueue<string> Requests { get; } = [];
    /// <summary>Each entry answers one request in place of the provider's own answer.</summary>
    public ConcurrentQueue<Func<HttpContext, Task>> Instead { get; } = [];
    public int Paid => _payments.Values.Count(p => p.Outcome == ProviderOutcome.Accepted);
    public string Url => _app.Urls.First() + "/test-psp/";

    private HttpProvider()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        var payments = _app.MapGroup("/test-psp/payments");
        payments.MapPut("/{key:guid}", (Guid key, HttpContext http) =>
            AnswerAsync(http, _payments.GetOrAdd(key,
                _ => new(ProviderOutcome.Accepted, $"HTTP-{Interlocked.Increment(ref _reference)}"))));
        payments.MapGet("/{key:guid}", (Guid key, HttpContext http) =>
            AnswerAsync(http, _payments.GetValueOrDefault(key)));
        payments.MapPost("/{key:guid}/cancel", (Guid key, HttpContext http) =>
            AnswerAsync(http, _payments.GetOrAdd(key, Cancelled)));
    }

    public static async Task<HttpProvider> StartAsync()
    {
        var provider = new HttpProvider();
        await provider._app.StartAsync(TestContext.Current.CancellationToken);
        return provider;
    }

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private Task AnswerAsync(HttpContext http, ProviderAnswer? answer)
    {
        Requests.Enqueue(http.Request.Method);
        if (Instead.TryDequeue(out var instead))
            return instead(http);
        if (answer is not null)
            return http.Response.WriteAsJsonAsync(new { status = answer.Outcome.ToString(), answer.Reference });
        http.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }
}

public static class Wait
{
    public static async Task UntilAsync(Func<Task<bool>> condition, string operation, TimeSpan? timeout = null)
    {
        // Generous default: a cold start on a busy machine has taken longer than 30 s.
        var start = Stopwatch.StartNew();
        while (!await condition())
        {
            if (start.Elapsed >= (timeout ?? TimeSpan.FromMinutes(2)))
                throw new TimeoutException($"Timed out waiting for {operation}.");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }
}
