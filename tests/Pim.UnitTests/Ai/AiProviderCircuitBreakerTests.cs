using Pim.Infrastructure.Ai;
using Xunit;

namespace Pim.UnitTests.Ai;

public sealed class AiProviderCircuitBreakerTests
{
    [Fact]
    public async Task LocalSendRejectionDoesNotOpenProviderCircuit()
    {
        var breaker = new AiProviderCircuitBreaker();
        var inner = new RejectingHandler();
        using var handler = new AiProviderCircuitBreakerHandler(breaker)
        {
            InnerHandler = inner
        };
        using var client = new HttpClient(handler);
        var endpoint = new Uri("https://provider.test/v1/chat/completions");

        for (var attempt = 0; attempt < AiProviderCircuitBreaker.FailureThreshold; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            await Assert.ThrowsAsync<AiProviderSendRejectedException>(
                () => client.SendAsync(request));
        }

        Assert.Equal(AiProviderCircuitBreaker.FailureThreshold, inner.Rejections);
        var decision = breaker.Enter("https://provider.test/v1/chat/completions");
        Assert.True(decision.Allowed);
        Assert.Equal(0, decision.FailureCount);
    }

    private sealed class RejectingHandler : HttpMessageHandler
    {
        public int Rejections { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            Rejections++;
            throw new AiProviderSendRejectedException();
        }
    }
}
