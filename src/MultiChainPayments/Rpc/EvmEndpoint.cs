// SPDX-FileCopyrightText: 2026 Genesis Studio LLC <studio@gnz.is>
//
// SPDX-License-Identifier: MCPL-1.0

using System;
using System.Collections.Generic;
using System.Threading;

namespace BTCPayServer.Plugins.MultiChainPayments.Rpc;

/// <summary>Everything needed to talk to one chain through one merchant RPC URL.</summary>
public sealed class EvmEndpoint : IDisposable
{
    private IEvmRpcClientLease? _rpcLease;
    private IdleCache<(IEvmRpcClient Rpc, int ChunkSize, string MulticallAddress), EvmEndpointFactory.ReaderCacheEntry>.Entry.Lease? _readerLease;
    private readonly IEvmRpcClient? _directRpc;
    private readonly IChainReader? _directReader;

    public EvmEndpoint(IEvmRpcClient rpc, IChainReader reader)
    {
        _directRpc = rpc;
        _directReader = reader;
    }

    internal EvmEndpoint(
        IEvmRpcClientLease rpcLease,
        IdleCache<(IEvmRpcClient Rpc, int ChunkSize, string MulticallAddress), EvmEndpointFactory.ReaderCacheEntry>.Entry.Lease readerLease)
    {
        _rpcLease = rpcLease;
        _readerLease = readerLease;
    }

    public IEvmRpcClient Rpc =>
        _rpcLease?.Value ?? _directRpc ?? throw new ObjectDisposedException(nameof(EvmEndpoint));

    public IChainReader Reader =>
        _readerLease?.Value.Reader ?? _directReader ?? throw new ObjectDisposedException(nameof(EvmEndpoint));

    public void Dispose()
    {
        try
        {
            Interlocked.Exchange(ref _readerLease, null)?.Dispose();
        }
        finally
        {
            Interlocked.Exchange(ref _rpcLease, null)?.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    ~EvmEndpoint() => Dispose();
}

public interface IEvmEndpointFactory
{
    EvmEndpoint Create(
        Uri rpcUrl,
        int multicallChunkSize,
        IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders = null);
    EvmEndpoint Create(
        Uri rpcUrl,
        int multicallChunkSize,
        string multicallAddress,
        IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders = null);
}

public sealed class EvmEndpointFactory : IEvmEndpointFactory, IDisposable
{
    private static readonly TimeSpan ReaderIdleTimeout = TimeSpan.FromMinutes(10);
    private readonly IdleCache<
        (IEvmRpcClient Rpc, int ChunkSize, string MulticallAddress), ReaderCacheEntry> _readers;
    private readonly IEvmRpcClientFactory _rpcFactory;

    internal sealed class ReaderCacheEntry(IChainReader reader, IEvmRpcClientLease rpcLease) : IDisposable
    {
        public IChainReader Reader { get; } = reader;

        public void Dispose()
        {
            try
            {
                if (Reader is IDisposable disposable)
                    disposable.Dispose();
            }
            finally
            {
                rpcLease.Dispose();
            }
        }
    }

    public EvmEndpointFactory(IEvmRpcClientFactory rpcFactory, TimeProvider timeProvider)
    {
        _rpcFactory = rpcFactory;
        _readers = new IdleCache<
            (IEvmRpcClient Rpc, int ChunkSize, string MulticallAddress), ReaderCacheEntry>(
            timeProvider, ReaderIdleTimeout);
    }

    public EvmEndpoint Create(
        Uri rpcUrl,
        int multicallChunkSize,
        IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders = null)
        => Create(rpcUrl, multicallChunkSize, Multicall3.Address, rpcHeaders);

    public EvmEndpoint Create(
        Uri rpcUrl,
        int multicallChunkSize,
        string multicallAddress,
        IReadOnlyList<KeyValuePair<string, string>>? rpcHeaders = null)
    {
        var rpcLease = _rpcFactory.Acquire(rpcUrl, rpcHeaders);
        try
        {
            var rpc = rpcLease.Value;
            var key = (rpc, multicallChunkSize, multicallAddress);
            var readerLease = _readers.GetOrCreate(key, k => new ReaderCacheEntry(
                new ChainReader(
                    k.Rpc,
                    new Multicall3(k.Rpc, k.ChunkSize, k.MulticallAddress),
                    k.MulticallAddress,
                    k.ChunkSize),
                rpcLease.Clone()));
            return new EvmEndpoint(rpcLease, readerLease);
        }
        catch
        {
            rpcLease.Dispose();
            throw;
        }
    }

    public void Dispose() => _readers.Dispose();
}
