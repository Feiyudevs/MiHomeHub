// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System.Net;
using MiHomeHub.Services.CameraMedia;
using Xunit;

namespace MiHomeHub.Tests;

public class CameraStreamRegistrationTests
{
    private const string BaseUrl = "http://127.0.0.1:4567";
    private const string Source = "xiaomi://example?did=test&channel=2&p2p=cloud&p2p_race=1";
    private const string Lan = "xiaomi://example?did=test&channel=2&quick_lan=1";

    private sealed class Api(params HttpResponseMessage[] replies) : HttpMessageHandler
    {
        internal readonly List<string> Requests = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Requests.Add($"{request.Method} {request.RequestUri!.AbsoluteUri}");
            return Task.FromResult(replies[Requests.Count - 1]);
        }
    }

    private static HttpResponseMessage Ok(string json = "{}")
        => new(HttpStatusCode.OK) { Content = new StringContent(json) };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReconnectRestoresMissingOrIdleLensWithoutDeletingOthers(bool missing)
    {
        var api = new Api(missing ? new(HttpStatusCode.NotFound) : Ok("""{"consumers":null}"""), Ok());
        using var client = new HttpClient(api);
        Assert.Equal(Source, await CameraStreamRegistration.PutAsync(client, BaseUrl, "test-lens2", Source, Lan, default));
        Assert.Equal(new[]
        {
            $"GET {BaseUrl}/api/streams?src=test-lens2",
            $"PUT {BaseUrl}/api/streams?name=test-lens2&src={Uri.EscapeDataString(Source)}",
        }, api.Requests);
    }

    [Theory]
    [InlineData(Lan)]
    [InlineData(Source)]
    public async Task SharedViewerKeepsItsSession(string requested)
    {
        var api = new Api(Ok("""{"consumers":[{"id":3}]}"""));
        using var client = new HttpClient(api);
        Assert.Equal(Lan, await CameraStreamRegistration.PutAsync(client, BaseUrl, "test", requested, Lan, default));
        Assert.Single(api.Requests);
        Assert.StartsWith("GET ", api.Requests[0]);
    }

    [Theory]
    [InlineData(Source, true)]
    [InlineData("xiaomi://example?did=test&channel=1", false)]
    public async Task BadConfigWriteChecksActualProducer(string actual, bool success)
    {
        var api = new Api(new(HttpStatusCode.BadRequest), Ok($$"""{"producers":[{"url":"{{actual}}"}]}"""));
        using var client = new HttpClient(api);
        Assert.Equal(success ? Source : null, await CameraStreamRegistration.PutAsync(client, BaseUrl, "test", Source, null, default));
        Assert.Equal(2, api.Requests.Count);
    }

    [Fact]
    public async Task TemporaryFailureAndCancellationDoNotDeleteStreams()
    {
        var api = new Api(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable), Ok());
        using var client = new HttpClient(api);
        Assert.Null(await CameraStreamRegistration.PutAsync(client, BaseUrl, "test", Source, null, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CameraStreamRegistration.PutAsync(client, BaseUrl, "test", Source, Source, new CancellationToken(true)));
        Assert.Single(api.Requests);
        Assert.StartsWith("PUT ", api.Requests[0]);
    }
}
