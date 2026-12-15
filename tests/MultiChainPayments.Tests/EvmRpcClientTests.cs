using System.Net;
using System.Numerics;
using System.Text;
using System.Text.Json;
using BTCPayServer.Plugins.MultiChainPayments.Chains.Common;
using BTCPayServer.Plugins.MultiChainPayments.Rpc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class EvmRpcClientTests
{
    private const string Endpoint = "https://rpc.example/secret/path?key=private";

    [Fact]
    public async Task BulkCallsAreSentIndividuallyAndPreserveResultOrder()
    {
        var requests = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var handler = new JsonRpcHandler(body =>
        {
            requests.Enqueue(body);
            using var document = JsonDocument.Parse(body);
            return document.RootElement.GetProperty("params")[0].GetProperty("to").GetString() ==
                   "0x2222222222222222222222222222222222222222"
                ? SingleError(body)
                : Single(body, "\"0x11\"");
        });
        using var client = CreateClient(handler);

        var result = await client.CallBatch(
        [
            new CallRequest("0x1111111111111111111111111111111111111111", [0x01]),
            new CallRequest("0x2222222222222222222222222222222222222222", [0x02])
        ], ct: TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Count);
        Assert.True(result[0].Success);
        Assert.Equal([0x11], result[0].Data);
        Assert.False(result[1].Success);
        Assert.Equal(2, requests.Count);
        Assert.All(requests, request =>
        {
            using var document = JsonDocument.Parse(request);
            Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
        });
    }

    [Fact]
    public async Task GetBalanceBatchMapsMixedSuccessAndErrorEntries()
    {
        using var handler = new JsonRpcHandler(body =>
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.GetProperty("params")[1].GetString() == "0x14"
                ? SingleError(body)
                : Single(body, "\"0x11\"");
        });
        using var client = CreateClient(handler);

        var result = await client.GetBalanceBatch(
            "0x1111111111111111111111111111111111111111",
            [10, 20],
            TestContext.Current.CancellationToken);

        Assert.Equal(2, result.Count);
        Assert.Equal(new BigInteger(17), result[0]);
        Assert.Null(result[1]);
    }

    [Fact]
    public async Task NullCodeResponseMapsToEmptyCodeAndInvalidJsonMapsToTypedError()
    {
        using var nullHandler = new JsonRpcHandler(body => Single(body, "null"));
        using var client = CreateClient(nullHandler);

        Assert.Equal("0x", await client.GetCode(
            "0x1111111111111111111111111111111111111111",
            ct: TestContext.Current.CancellationToken));

        using var invalidHandler = new JsonRpcHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{ invalid json") });
        using var invalidClient = CreateClient(invalidHandler);
        var exception = await Assert.ThrowsAsync<ChainRpcException>(() => invalidClient.GetCode(
            "0x1111111111111111111111111111111111111111",
            ct: TestContext.Current.CancellationToken));
        Assert.Contains("request failed", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/secret/path", exception.Message);
        Assert.DoesNotContain("key=private", exception.Message);
    }

    [Fact]
    public async Task GetTransferLogsFiltersByTokenAddressAndRecipient()
    {
        string? requestBody = null;
        using var handler = new JsonRpcHandler(body =>
        {
            requestBody = body;
            return Single(body, "[]");
        });
        using var client = CreateClient(handler);

        await client.GetTransferLogs(
            10,
            20,
            ["0x1111111111111111111111111111111111111111"],
            ["0x2222222222222222222222222222222222222222"],
            TestContext.Current.CancellationToken);

        using var document = JsonDocument.Parse(requestBody!);
        var filter = document.RootElement.GetProperty("params")[0];
        Assert.Equal(
            ["0x1111111111111111111111111111111111111111"],
            filter.GetProperty("address").EnumerateArray().Select(address => address.GetString()));
    }

    [Theory]
    [InlineData(-32602, "block range is too large")]
    [InlineData(-32000, "query returned more than 10000 results")]
    public async Task GetTransferLogsHalvesRangeForProviderLimitErrors(int code, string message)
    {
        var ranges = new List<(long From, long To)>();
        using var handler = new JsonRpcHandler(body =>
        {
            using var document = JsonDocument.Parse(body);
            var request = document.RootElement;
            var id = request.GetProperty("id").GetRawText();
            var filter = request.GetProperty("params")[0];
            var from = Convert.ToInt64(filter.GetProperty("fromBlock").GetString()![2..], 16);
            var to = Convert.ToInt64(filter.GetProperty("toBlock").GetString()![2..], 16);
            ranges.Add((from, to));
            if (to - from > 1)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"error\":{{\"code\":{code},\"message\":\"{message}\"}}}}",
                        Encoding.UTF8, "application/json")
                };
            return Json(new JsonObjectResponse(id, "[]"));
        });
        using var client = CreateClient(handler);

        var result = await client.GetTransferLogs(
            10, 13, [],
            ["0x2222222222222222222222222222222222222222"],
            TestContext.Current.CancellationToken);

        Assert.Empty(result);
        Assert.Equal([(10L, 13L), (10L, 11L), (12L, 13L)], ranges);
    }

    [Fact]
    public async Task GetTransferLogsTreatsLimitExceededAsRateLimitedInsteadOfSplitting()
    {
        var requests = 0;
        using var handler = new JsonRpcHandler(body =>
        {
            requests++;
            return RpcError(body, -32005, "limit exceeded: eth_getLogs");
        });
        using var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<ChainRpcException>(() => client.GetTransferLogs(
            10, 13, [], ["0x2222222222222222222222222222222222222222"],
            TestContext.Current.CancellationToken));

        Assert.True(exception.RateLimited);
        Assert.Equal(1, requests);
    }

    [Fact]
    public async Task GetTransferLogsClassifiesAddressAndTopicCapsSeparatelyFromRangeLimits()
    {
        var requests = 0;
        using var handler = new JsonRpcHandler(body =>
        {
            requests++;
            return RpcError(body, -32602, "exceed max addresses or topics per search position");
        });
        using var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<RpcLogRecipientLimitException>(() => client.GetTransferLogs(
            10, 13, [], ["0x2222222222222222222222222222222222222222"],
            TestContext.Current.CancellationToken));

        Assert.Equal(1, requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.Found, false)]
    public async Task HttpStatusesAreMappedToTransientOrRejectedFailures(
        HttpStatusCode status, bool transient)
    {
        using var handler = new JsonRpcHandler(_ =>
            new HttpResponseMessage(status) { Content = new StringContent("failure") });
        using var client = CreateClient(handler);

        var exception = await Assert.ThrowsAsync<ChainRpcException>(() => client.GetCode(
            "0x1111111111111111111111111111111111111111",
            ct: TestContext.Current.CancellationToken));

        Assert.Equal(transient, exception.Transient);
        Assert.DoesNotContain("/secret/path", exception.Message);
        Assert.DoesNotContain("key=private", exception.Message);
    }

    [Fact]
    public async Task RateLimitHandlerPreservesRetryAfter()
    {
        using var innerHandler = new JsonRpcHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(
                TimeSpan.FromSeconds(7));
            return response;
        });
        using var handler = new RetryAfterResponseHandler(innerHandler);
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent("")
        };

        var exception = await Assert.ThrowsAsync<RpcRateLimitHttpRequestException>(() =>
            client.SendAsync(request, TestContext.Current.CancellationToken));

        Assert.Equal(TimeSpan.FromSeconds(7), exception.RetryAfter);
    }

    [Fact]
    public async Task ScopedRequestTimeoutCancelsTheHttpRequest()
    {
        using var innerHandler = new BlockingHandler();
        using var handler = new RetryAfterResponseHandler(innerHandler);
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
        {
            Content = new StringContent("")
        };

        using (RpcExecutionPolicy.LimitRetries(1, TimeSpan.FromMilliseconds(100)))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(request));
    }

    [Fact]
    public async Task RetriesHttp429AfterServerRetryAfter()
    {
        var requests = 0;
        using var innerHandler = new JsonRpcHandler(body =>
        {
            if (Interlocked.Increment(ref requests) > 1)
                return Single(body, "\"0x11\"");

            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(
                TimeSpan.FromMilliseconds(1500));
            return response;
        });
        using var handler = new RetryAfterResponseHandler(innerHandler);
        using var http = new HttpClient(handler, disposeHandler: false);
        using var client = new EvmRpcClient(
            http,
            new HttpClient(),
            new Uri(Endpoint),
            NullLogger<EvmRpcClient>.Instance,
            new EvmRpcOptions { MaxRetries = 1, RetryBaseDelay = TimeSpan.Zero });
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();

        var code = await client.GetCode(
            "0x1111111111111111111111111111111111111111",
            ct: TestContext.Current.CancellationToken);

        Assert.Equal("0x11", code);
        Assert.Equal(2, requests);
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(1500));
    }

    [Fact]
    public async Task IndividualBulkCallUsesExistingRetryPolicyForHttp429()
    {
        var requests = 0;
        using var handler = new JsonRpcHandler(body =>
            Interlocked.Increment(ref requests) < 3
                ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                : Single(body, "\"0x11\""));
        using var client = CreateClient(handler, maxRetries: 2);

        var results = await client.CallBatch(
            [new CallRequest("0x1111111111111111111111111111111111111111", [0x01])],
            ct: TestContext.Current.CancellationToken);

        Assert.True(results[0].Success);
        Assert.Equal([0x11], results[0].Data);
        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task IndividualBulkCallStopsAfterConfiguredHttp429Retries()
    {
        var requests = 0;
        using var handler = new JsonRpcHandler(_ =>
        {
            Interlocked.Increment(ref requests);
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        });
        using var client = CreateClient(handler, maxRetries: 3);

        var exception = await Assert.ThrowsAsync<ChainRpcException>(() => client.CallBatch(
            [new CallRequest("0x1111111111111111111111111111111111111111", [0x01])],
            ct: TestContext.Current.CancellationToken));

        Assert.Equal(4, requests);
        Assert.Equal(429, exception.Code);
        Assert.True(exception.Transient);
    }

    [Fact]
    public async Task RetriesJsonRpcRateLimitErrorsWithoutProviderSpecificCodes()
    {
        var requests = 0;
        using var handler = new JsonRpcHandler(body =>
            Interlocked.Increment(ref requests) == 1
                ? RpcError(body, -32000, "request rate limit exceeded")
                : Single(body, "\"0x11\""));
        using var client = CreateClient(handler, maxRetries: 1);

        var code = await client.GetCode(
            "0x1111111111111111111111111111111111111111",
            ct: TestContext.Current.CancellationToken);

        Assert.Equal("0x11", code);
        Assert.Equal(2, requests);
    }

    private static EvmRpcClient CreateClient(JsonRpcHandler handler, int maxRetries = 0) =>
        new(new HttpClient(handler, disposeHandler: false), new HttpClient(), new Uri(Endpoint),
            NullLogger<EvmRpcClient>.Instance,
            new EvmRpcOptions { MaxRetries = maxRetries, RetryBaseDelay = TimeSpan.Zero });

    private static HttpResponseMessage Single(string request, string result)
    {
        using var document = JsonDocument.Parse(request);
        var id = document.RootElement.GetProperty("id").GetRawText();
        return Json(new JsonObjectResponse(id, result));
    }

    private static HttpResponseMessage SingleError(string request)
    {
        using var document = JsonDocument.Parse(request);
        var id = document.RootElement.GetProperty("id").GetRawText();
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"error\":{{\"code\":-32000,\"message\":\"failed\"}}}}",
                Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage RpcError(string request, int code, string message)
    {
        using var document = JsonDocument.Parse(request);
        var id = document.RootElement.GetProperty("id").GetRawText();
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"error\":{{\"code\":{code},\"message\":\"{message}\"}}}}",
                Encoding.UTF8, "application/json")
        };
    }

    private static HttpResponseMessage Json(JsonObjectResponse response) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $"{{\"jsonrpc\":\"2.0\",\"id\":{response.Id},\"result\":{response.Result}}}",
                Encoding.UTF8, "application/json")
        };

    private sealed record JsonObjectResponse(string Id, string Result);

    private sealed class JsonRpcHandler(Func<string, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return response(body);
        }
    }

    private sealed class BlockingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Request was not cancelled.");
        }
    }
}
