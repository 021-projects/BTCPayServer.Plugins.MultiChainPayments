using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using BTCPayServer.Plugins.MultiChainPayments.Controllers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace MultiChainPayments.Tests;

public sealed class ControllerSecurityTests
{
    private static readonly Type[] Controllers =
    [
        typeof(UIChainStoreController),
        typeof(UIFungibleTokenStoreController),
        typeof(UIFungibleTokenServerController),
        typeof(UISweepStoreController)
    ];

    [Fact]
    public void EveryControllerRequiresAuthorization()
    {
        foreach (var controller in Controllers)
        {
            var authorization = controller.GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
                .Cast<AuthorizeAttribute>()
                .ToList();

            Assert.NotEmpty(authorization);
            Assert.Contains(authorization, attribute => !string.IsNullOrWhiteSpace(attribute.Policy));
        }
    }

    [Fact]
    public void EveryPostActionRequiresAntiForgeryValidation()
    {
        foreach (var controller in Controllers)
        foreach (var action in controller.GetMethods()
                     .Where(method => method.GetCustomAttributes(typeof(HttpPostAttribute), inherit: true).Length > 0))
        {
            var validatesAntiForgery =
                action.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), inherit: true).Length > 0 ||
                controller.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), inherit: true).Length > 0;

            Assert.True(validatesAntiForgery, $"{controller.Name}.{action.Name} must validate anti-forgery tokens.");
        }
    }

    [Fact]
    public void SweepApplicationFilesAreAvailableFromEmbeddedManifest()
    {
        var resources = new ManifestEmbeddedFileProvider(
            typeof(UISweepStoreController).Assembly, "Resources/Sweep");

        Assert.True(resources.GetFileInfo("sweep/index.html").Exists);
        Assert.Contains(resources.GetDirectoryContents("_astro"),
            file => file.Name.EndsWith(".css", StringComparison.Ordinal));
    }

    [Fact]
    public void SweepTextAssetsRewriteTheBasePathPlaceholder()
    {
        var rewritten = UISweepStoreController.RewriteBasePath(
            "fetch(`/__MCPAY_BASE__/config.json`)",
            "stores/store/mcpay/eth/sweep");

        Assert.Equal("fetch(`/stores/store/mcpay/eth/sweep/config.json`)", rewritten);
    }

    [Fact]
    public void SweepIndexHashesInlineScriptsButNotExternalAssets()
    {
        const string html = """
            <script src="/_astro/app.js"></script>
            <script>window.sweepReady = true;</script>
            """;
        var expectedHash = Convert.ToBase64String(
            SHA256.HashData(Encoding.UTF8.GetBytes("window.sweepReady = true;")));

        var hashes = UISweepStoreController.CreateScriptHashes(html);

        Assert.Equal(expectedHash, Assert.Single(hashes));
    }

    [Fact]
    public void SweepControllerDoesNotExposeIndexRoute()
    {
        var indexRoutes = typeof(UISweepStoreController)
            .GetMethod(nameof(UISweepStoreController.Index))!
            .GetCustomAttributes(typeof(HttpGetAttribute), inherit: true)
            .Cast<HttpGetAttribute>();

        Assert.Contains(indexRoutes, route => string.IsNullOrEmpty(route.Template));
        Assert.DoesNotContain(indexRoutes, route => route.Template == "index");
    }

    private sealed class CapturingResponseFeature : IHttpResponseFeature
    {
        private readonly List<(Func<object, Task> Callback, object State)> _onStarting = [];

        public int StatusCode { get; set; } = 200;
        public string? ReasonPhrase { get; set; }
        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();
        public Stream Body { get; set; } = Stream.Null;
        public bool HasStarted { get; private set; }

        public void OnStarting(Func<object, Task> callback, object state) =>
            _onStarting.Add((callback, state));

        public void OnCompleted(Func<object, Task> callback, object state) { }

        public async Task FireOnStarting()
        {
            for (var i = _onStarting.Count - 1; i >= 0; i--)
                await _onStarting[i].Callback(_onStarting[i].State);
            HasStarted = true;
        }
    }
}
