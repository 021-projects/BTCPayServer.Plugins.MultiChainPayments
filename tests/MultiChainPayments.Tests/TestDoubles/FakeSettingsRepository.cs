using BTCPayServer.Abstractions.Contracts;
using Newtonsoft.Json;

namespace MultiChainPayments.Tests.TestDoubles;

public sealed class FakeSettingsRepository : ISettingsRepository
{
    public object? Setting { get; set; }
    public int Updates { get; private set; }

    public Task<T?> GetSettingAsync<T>(string? name = null) where T : class
    {
        if (Setting is null)
            return Task.FromResult<T?>(null);
        if (Setting is T typed)
            return Task.FromResult<T?>(typed);
        if (Setting is string json)
            return Task.FromResult(JsonConvert.DeserializeObject<T>(json));
        throw new JsonSerializationException($"Cannot deserialize stored test setting as {typeof(T).Name}.");
    }

    public Task UpdateSetting<T>(T obj, string? name = null) where T : class
    {
        Setting = obj;
        Updates++;
        return Task.CompletedTask;
    }

    public Task<T> WaitSettingsChanged<T>(CancellationToken cancellationToken = default) where T : class =>
        Task.FromException<T>(new NotSupportedException("The test settings repository has no change stream."));
}
