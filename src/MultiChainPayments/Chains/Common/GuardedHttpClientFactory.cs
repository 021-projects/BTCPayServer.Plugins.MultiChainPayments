// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.MultiChainPayments.Chains.Common;

public sealed class GuardedHttpClientFactory : IDisposable
{
    private readonly SocketsHttpHandler _handler;
    private readonly int _responseBufferLimitBytes;
    private readonly object _gate = new();
    private int _clientLeases;
    private bool _disposeRequested;
    private bool _disposed;

    private sealed class LifetimeLease(GuardedHttpClientFactory owner) : IDisposable
    {
        private GuardedHttpClientFactory? _owner = owner;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.ReleaseClientLease();
            GC.SuppressFinalize(this);
        }

        ~LifetimeLease() => Dispose();
    }

    public GuardedHttpClientFactory(
        RpcUrlPolicy policy,
        TimeSpan connectTimeout,
        int responseBufferLimitBytes = 16 * 1024 * 1024)
    {
        _responseBufferLimitBytes = responseBufferLimitBytes;
        _handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectCallback = policy.ConnectGuardedAsync,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = connectTimeout
        };
    }

    public HttpClient Create(TimeSpan timeout)
    {
        var handler = new RetryAfterResponseHandler(new SharedHandlerProxy(_handler));
        var client = new HttpClient(handler)
        {
            Timeout = timeout,
            MaxResponseContentBufferSize = _responseBufferLimitBytes
        };
        return client;
    }

    private sealed class SharedHandlerProxy(HttpMessageHandler sharedHandler) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker _invoker = new(sharedHandler, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            _invoker.SendAsync(request, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _invoker.Dispose();
        }
    }

    public IDisposable AcquireClientLease()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposeRequested, this);
            _clientLeases++;
            return new LifetimeLease(this);
        }
    }

    private void ReleaseClientLease()
    {
        lock (_gate)
        {
            _clientLeases--;
            DisposeHandlerIfUnused();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposeRequested = true;
            DisposeHandlerIfUnused();
        }
    }

    private void DisposeHandlerIfUnused()
    {
        if (_disposeRequested && _clientLeases == 0 && !_disposed)
        {
            _disposed = true;
            _handler.Dispose();
        }
    }
}
