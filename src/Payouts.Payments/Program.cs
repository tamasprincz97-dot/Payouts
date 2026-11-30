using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;
using Payouts.Messaging;
using Payouts.Payments;
using Polly;

var app = PaymentsApp.Build(args);
await app.EnsureServiceSchemaAsync<PaymentsDbContext>();
await app.RunAsync();

namespace Payouts.Payments
{
    public static class PaymentsApp
    {
        public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                Args = args,
                ApplicationName = typeof(PaymentsApp).Assembly.GetName().Name,
            });
            configure?.Invoke(builder);
            builder.UsePayoutsMessaging<PaymentsDbContext>(typeof(PaymentHandler));
            builder.Services.AddKeyedSingleton<HttpClient>("provider", (services, _) =>
            {
                var settings = services.GetRequiredService<ProviderSettings>();
                // No retry. The timeout sits inside the breaker so that a provider that hangs counts as a failure.
                var pipeline = new ResiliencePipelineBuilder<HttpResponseMessage>()
                    .AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
                    {
                        FailureRatio = 0.5,
                        SamplingDuration = TimeSpan.FromSeconds(30),
                        MinimumThroughput = settings.CircuitMinimumCalls,
                        BreakDuration = settings.CircuitBreakDuration,
                    })
                    .AddTimeout(settings.CallTimeout)
                    .Build();
                return new HttpClient(new ResilienceHandler(pipeline)
                {
                    InnerHandler = new SocketsHttpHandler
                    {
                        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                        AllowAutoRedirect = false,
                    },
                })
                {
                    BaseAddress = settings.BaseUrl,
                    // Longer than the pipeline timeout, which must fire first to count; this one bounds reading the body.
                    Timeout = settings.CallTimeout * 2,
                };
            });
            builder.Services.TryAddSingleton<IPaymentProvider>(services =>
                services.GetRequiredService<ProviderSettings>().BaseUrl is not null
                    ? new HttpPaymentProvider(services.GetRequiredKeyedService<HttpClient>("provider"))
                    : new SimulatedProvider());
            builder.Services.AddOptions<ProviderSettings>()
                .BindConfiguration(ProviderSettings.Section)
                .ValidateDataAnnotations()
                .Validate(settings => ProviderSettings.IsValidBaseUrl(settings.BaseUrl),
                    "Provider:BaseUrl must be an absolute HTTP(S) URL with no credentials, query, or fragment. A path must end with '/'.")
                .ValidateOnStart();
            builder.Services.AddSingleton(provider => provider.GetRequiredService<IOptions<ProviderSettings>>().Value);
            builder.Services.AddHostedService<PaymentReconciler>();
            var app = builder.Build();
            app.MapHealthChecks("/health");
            return app;
        }
    }
}
