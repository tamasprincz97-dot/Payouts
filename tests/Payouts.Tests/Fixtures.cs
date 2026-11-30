using System.Diagnostics;
using Npgsql;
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
