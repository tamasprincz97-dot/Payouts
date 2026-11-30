using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Security.Cryptography;

namespace Payouts.Payments;

public enum ProviderOutcome
{
    Accepted,
    Rejected,
    Cancelled, // final: no payout under this key, now or later
    Unknown,   // sent, not decided or not heard back
    NotFound,  // the provider has no record of this key
}

public sealed record ProviderAnswer(ProviderOutcome Outcome, string? Reference = null);

/// <summary>Submissions with the same key must be idempotent during the configured retention window.</summary>
public interface IPaymentProvider
{
    Task<ProviderAnswer> SubmitAsync(Guid key, string beneficiary, decimal amount, CancellationToken ct);
    /// <summary>Returns NotFound when the provider has no record for the key.</summary>
    Task<ProviderAnswer> GetAsync(Guid key, CancellationToken ct);
    /// <summary>Returns Cancelled only if even a delayed submit with this key can no longer pay.</summary>
    Task<ProviderAnswer> CancelAsync(Guid key, CancellationToken ct);
}

public sealed record ProviderSettings
{
    public const string Section = "Provider";

    [Range(typeof(TimeSpan), "00:00:00.100", "1.00:00:00")]
    public TimeSpan CheckDelay { get; init; } = TimeSpan.FromSeconds(2);

    [Range(0, 100)]
    public int MaxChecks { get; init; } = 8;

    [Range(typeof(TimeSpan), "00:00:01", "1.00:00:00")]
    public TimeSpan ReconcileInterval { get; init; } = TimeSpan.FromMinutes(1);

    [Range(typeof(TimeSpan), "00:00:01", "30.00:00:00")]
    public TimeSpan IdempotencyWindow { get; init; } = TimeSpan.FromHours(24);

    public Uri? BaseUrl { get; init; }

    [Range(typeof(TimeSpan), "00:00:00.100", "00:05:00")]
    public TimeSpan CallTimeout { get; init; } = TimeSpan.FromSeconds(10);

    [Range(typeof(TimeSpan), "00:00:00.500", "01:00:00")]
    public TimeSpan CircuitBreakDuration { get; init; } = TimeSpan.FromSeconds(30);

    // Calls within the sampling window before the circuit may open; it opens when half of them failed.
    [Range(2, 1000)]
    public int CircuitMinimumCalls { get; init; } = 5;

    internal static bool IsValidBaseUrl(Uri? url) => url is null
        || (url.IsAbsoluteUri && url.Scheme is "http" or "https" && url.Host.Length != 0
            && url.UserInfo.Length == 0 && url.Query.Length == 0 && url.Fragment.Length == 0
            && url.AbsolutePath.EndsWith('/'));

    internal TimeSpan DelayForCheck(int attempt) =>
        TimeSpan.FromTicks((long)Math.Min(TimeSpan.TicksPerDay, CheckDelay.Ticks * Math.Pow(2, attempt - 1)));

    /// <summary>The longest a payment's own calls and scheduled checks can take: every check delay and every call timing out.</summary>
    internal TimeSpan TimeForOwnChecks() =>
        Enumerable.Range(1, MaxChecks).Aggregate(CallTimeout * (MaxChecks + 1), (total, attempt) => total + DelayForCheck(attempt));
}

public sealed class HttpPaymentProvider(HttpClient http) : IPaymentProvider
{
    public Task<ProviderAnswer> SubmitAsync(Guid key, string beneficiary, decimal amount, CancellationToken ct) =>
        SendAsync(new(HttpMethod.Put, $"payments/{key}") { Content = JsonContent.Create(new Order(beneficiary, amount)) }, ct);

    public Task<ProviderAnswer> GetAsync(Guid key, CancellationToken ct) => SendAsync(new(HttpMethod.Get, $"payments/{key}"), ct);

    public Task<ProviderAnswer> CancelAsync(Guid key, CancellationToken ct) =>
        SendAsync(new(HttpMethod.Post, $"payments/{key}/cancel"), ct);

    private async Task<ProviderAnswer> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using (request)
        using (var response = await http.SendAsync(request, ct))
        {
            if (response.StatusCode == HttpStatusCode.NotFound && request.Method == HttpMethod.Get)
                return new(ProviderOutcome.NotFound);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<Body>(ct);
            return body?.Status switch
            {
                nameof(ProviderOutcome.Accepted) when !string.IsNullOrWhiteSpace(body.Reference) => new(ProviderOutcome.Accepted, body.Reference),
                nameof(ProviderOutcome.Rejected) => new(ProviderOutcome.Rejected),
                nameof(ProviderOutcome.Cancelled) => new(ProviderOutcome.Cancelled),
                _ => new(ProviderOutcome.Unknown),
            };
        }
    }

    private sealed record Order(string Beneficiary, decimal Amount);
    private sealed record Body(string? Status, string? Reference);
}

public sealed class SimulatedProvider : IPaymentProvider
{
    private static readonly ProviderAnswer Cancelled = new(ProviderOutcome.Cancelled);
    private readonly ConcurrentDictionary<Guid, ProviderAnswer> payments = new();

    public Task<ProviderAnswer> SubmitAsync(Guid key, string beneficiary, decimal amount, CancellationToken ct) =>
        Task.FromResult(payments.GetOrAdd(key, _ => beneficiary switch
        {
            "DEMOAPPROVE" => new(ProviderOutcome.Accepted, "SIM-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6))),
            "DEMOTIMEOUT" => new(ProviderOutcome.Unknown),
            _ => new(ProviderOutcome.Rejected),
        }));

    public Task<ProviderAnswer> GetAsync(Guid key, CancellationToken ct) =>
        Task.FromResult(payments.GetValueOrDefault(key) ?? new(ProviderOutcome.NotFound));

    public Task<ProviderAnswer> CancelAsync(Guid key, CancellationToken ct) =>
        Task.FromResult(payments.AddOrUpdate(key, Cancelled,
            (_, current) => current.Outcome == ProviderOutcome.Unknown ? Cancelled : current));
}
