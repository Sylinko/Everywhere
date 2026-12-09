using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Everywhere.Authentication;
using Everywhere.Core.Tests.Configuration;
using Everywhere.Modding.Abstractions;
using NSubstitute;

namespace Everywhere.Core.Tests.Authentication;

[NonParallelizable]
public sealed class AuthenticationInfrastructureTests
{
    [Test]
    public async Task LoopbackAuthorizationReceiver_RejectsInvalidRequestsWithoutConsumingAttempt_AndAcceptsValidCallback()
    {
        using var receiver = LoopbackAuthorizationReceiver.Start(callbackPath: "/auth/callback");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var receiveTask = receiver.ReceiveAsync(cts.Token);

        using var client = new HttpClient();
        var wrongPath = await client.GetAsync(
            new Uri(receiver.Attempt.RedirectUri, "/wrong?state=" + Uri.EscapeDataString(receiver.Attempt.State) + "&code=bad"),
            cts.Token);
        var wrongState = await client.GetAsync(
            $"{receiver.Attempt.RedirectUri}?state=wrong&code=bad",
            cts.Token);
        var valid = await client.GetAsync(
            $"{receiver.Attempt.RedirectUri}?state={Uri.EscapeDataString(receiver.Attempt.State)}&code=good_code",
            cts.Token);

        var parameters = await receiveTask;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(wrongPath.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(wrongState.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(valid.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(valid.Headers.CacheControl?.NoStore, Is.True);
            Assert.That(parameters["code"], Is.EqualTo("good_code"));
        }
    }

    [Test]
    public async Task AuthenticationSession_SingleFlightRefresh_SharesOneRemoteExchange()
    {
        var store = new InMemoryCredentialStore(CreateCredentials("expired-access", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(-5)));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCalls = 0;

        using var session = new TestAuthSession(
            store,
            async (creds, ct) =>
            {
                Interlocked.Increment(ref refreshCalls);
                await gate.Task.WaitAsync(ct);
                return CreateCredentials("fresh-access", "refresh-2", DateTimeOffset.UtcNow.AddHours(1));
            });

        await session.RestoreAsync(session.Snapshot.Lifetime);
        var lifetime = session.Snapshot.Lifetime;

        var leaseTask1 = session.AcquireLeaseAsync(lifetime);
        var leaseTask2 = session.AcquireLeaseAsync(lifetime);
        gate.SetResult();

        var leases = await Task.WhenAll(leaseTask1, leaseTask2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(refreshCalls, Is.EqualTo(1));
            Assert.That(leases[0]?.AccessToken, Is.EqualTo("fresh-access"));
            Assert.That(leases[1]?.AccessToken, Is.EqualTo("fresh-access"));
            Assert.That(store.Current?.RenewalPending, Is.False);
        }
    }

    [Test]
    public async Task AuthenticationSession_WhenRefreshOutcomeUnknown_MarksRenewalPendingAndBlocksRestore()
    {
        var store = new InMemoryCredentialStore(CreateCredentials("access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(-5)));
        using var session = new TestAuthSession(
            store,
            (_, _) => throw new AuthenticationException(
                new AuthenticationFailure(
                    AuthenticationRecovery.RetryLater,
                    "gateway_timeout",
                    HttpStatusCode.GatewayTimeout,
                    ExchangeOutcome: TokenExchangeOutcome.Unknown)));

        await session.RestoreAsync(session.Snapshot.Lifetime);
        await Assert.ThrowsAsync<AuthenticationException>(() => session.AcquireLeaseAsync(session.Snapshot.Lifetime));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(session.Snapshot.Connected, Is.False);
            Assert.That(store.Current?.RenewalPending, Is.True);
        }

        using var restored = new TestAuthSession(store, (_, _) => throw new AssertionException("Should not refresh"));
        await restored.RestoreAsync(restored.Snapshot.Lifetime);
        Assert.That(restored.Snapshot.Connected, Is.False);
        Assert.That(restored.Snapshot.Failure?.Code, Is.EqualTo("renewal_outcome_unknown"));
    }

    [Test]
    public async Task AuthenticationSession_WhenRefreshExplicitlyRejected_DeletesStoredCredentials()
    {
        var store = new InMemoryCredentialStore(CreateCredentials("access-1", "refresh-1", DateTimeOffset.UtcNow.AddMinutes(-5)));
        using var session = new TestAuthSession(
            store,
            (_, _) => throw new AuthenticationException(
                new AuthenticationFailure(
                    AuthenticationRecovery.SignIn,
                    "invalid_grant",
                    HttpStatusCode.BadRequest,
                    ExchangeOutcome: TokenExchangeOutcome.Rejected)));

        await session.RestoreAsync(session.Snapshot.Lifetime);
        var ex = await Assert.ThrowsAsync<AuthenticationException>(() => session.AcquireLeaseAsync(session.Snapshot.Lifetime));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex?.Failure.Recovery, Is.EqualTo(AuthenticationRecovery.SignIn));
            Assert.That(session.Snapshot.Connected, Is.False);
            Assert.That(store.Current, Is.Null);
        }
    }

    [Test]
    public async Task AuthenticationHttpHandler_RecoversOnceOn401ForBufferedPost_AndDoesNotRetry403OrSecond401()
    {
        var store = new InMemoryCredentialStore(CreateCredentials("stale-token", "refresh-1", DateTimeOffset.UtcNow.AddHours(1)));
        var refreshCalls = 0;
        using var session = new TestAuthSession(
            store,
            (_, _) =>
            {
                var count = Interlocked.Increment(ref refreshCalls);
                return Task.FromResult(CreateCredentials($"fresh-token-{count}", $"refresh-{count + 1}", DateTimeOffset.UtcNow.AddHours(1)));
            });
        await session.RestoreAsync(session.Snapshot.Lifetime);

        var sentBodies = new List<string>();
        var sentTokens = new List<string?>();
        var nextStatuses = new Queue<HttpStatusCode>([HttpStatusCode.Unauthorized, HttpStatusCode.OK, HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized]);

        using var transport = new RecordingHandler(async (request, ct) =>
        {
            sentTokens.Add(request.Headers.Authorization?.Parameter);
            sentBodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(nextStatuses.Dequeue());
        });
        using var authHandler = new AuthenticationHttpHandler(session, allowBodyReplay: true) { InnerHandler = transport };
        using var client = new HttpClient(authHandler);

        using var post1 = new HttpRequestMessage(HttpMethod.Post, "https://api.example.invalid/responses")
        {
            Content = new StringContent("""{"input":"hello"}""", Encoding.UTF8, "application/json")
        };
        using var resp1 = await client.SendAsync(post1);

        using var post403 = new HttpRequestMessage(HttpMethod.Post, "https://api.example.invalid/responses")
        {
            Content = new StringContent("""{"input":"forbidden"}""", Encoding.UTF8, "application/json")
        };
        using var resp403 = await client.SendAsync(post403);

        using var getDouble401 = new HttpRequestMessage(HttpMethod.Get, "https://api.example.invalid/models");
        using var respDouble401 = await client.SendAsync(getDouble401);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(resp1.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(resp403.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(respDouble401.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(refreshCalls, Is.EqualTo(2));
            Assert.That(sentTokens, Is.EqualTo(new[] { "stale-token", "fresh-token-1", "fresh-token-1", "fresh-token-1", "fresh-token-2" }));
            Assert.That(sentBodies[0], Is.EqualTo("""{"input":"hello"}"""));
            Assert.That(sentBodies[1], Is.EqualTo("""{"input":"hello"}"""));
        }
    }

    [Test]
    public async Task EncryptedProtectedStorage_IsolatesModNamespaceAndCleansUpKeys()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "Everywhere.AuthTests." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            using var secrets = new SecretStoreScope();
            var storedSecrets = new Dictionary<(string Service, string Account), string>();
            secrets.Store.GetSecret(Arg.Any<string>(), Arg.Any<string>())
                .Returns(call => storedSecrets.TryGetValue((call.ArgAt<string>(0), call.ArgAt<string>(1)), out var v) ? v : null);
            secrets.Store.When(s => s.SetSecret(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>()))
                .Do(call => storedSecrets[(call.ArgAt<string>(0), call.ArgAt<string>(1))] = call.ArgAt<string>(2));
            secrets.Store.When(s => s.DeleteSecret(Arg.Any<string>(), Arg.Any<string>()))
                .Do(call => storedSecrets.Remove((call.ArgAt<string>(0), call.ArgAt<string>(1))));
            secrets.Store.EnumerateAccounts(Arg.Any<string>())
                .Returns(call => storedSecrets.Keys.Where(k => k.Service == call.ArgAt<string>(0)).Select(k => k.Account).ToArray());

            var context = Substitute.For<IModContext>();
            context.ModId.Returns("alice.oauth");
            context.DataDirectory.Returns(tempRoot);

            var storage = context.CreateProtectedStorage("main");
            await using (await storage.AcquireAsync("slot-1", CancellationToken.None))
            {
                await storage.WriteAsync("slot-1", """{"secret":"top-secret-token"}""", CancellationToken.None);
                var loaded = await storage.ReadAsync("slot-1", CancellationToken.None);
                Assert.That(loaded, Is.EqualTo("""{"secret":"top-secret-token"}"""));
            }

            Assert.That(storedSecrets.Keys.Any(k => k.Service == "com.sylinko.everywhere"), Is.False);
            Assert.That(storedSecrets.ContainsKey(("com.sylinko.everywhere.mods", "mod:alice.oauth:main")), Is.True);

            var envelopeFiles = Directory.GetFiles(Path.Combine(tempRoot, "credentials", "main"), "*.protected");
            Assert.That(envelopeFiles, Has.Length.EqualTo(1));
            Assert.That(await File.ReadAllTextAsync(envelopeFiles[0]), Does.Not.Contain("top-secret-token"));

            ModProtectedStorageCleanup.DeleteKeysForMod("alice.oauth");
            Assert.That(storedSecrets.ContainsKey(("com.sylinko.everywhere.mods", "mod:alice.oauth:main")), Is.False);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static TokenCredentials CreateCredentials(string accessToken, string refreshToken, DateTimeOffset expiresAt) => new()
    {
        AccessToken = accessToken,
        RefreshToken = refreshToken,
        ExpiresAt = expiresAt
    };

    private sealed class InMemoryCredentialStore(TokenCredentials? initial = null) : ICredentialPersistence
    {
        private readonly SemaphoreSlim _semaphore = new(1, 1);
        public TokenCredentials? Current { get; private set; } = initial;

        public async Task<IAsyncDisposable> AcquireAsync(CancellationToken cancellationToken)
        {
            await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new Lease(_semaphore);
        }

        public Task<TokenCredentials?> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Current);

        public Task WriteAsync(TokenCredentials credentials, CancellationToken cancellationToken)
        {
            Current = credentials;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(CancellationToken cancellationToken)
        {
            Current = null;
            return Task.CompletedTask;
        }

        private sealed class Lease(SemaphoreSlim semaphore) : IAsyncDisposable
        {
            public ValueTask DisposeAsync()
            {
                semaphore.Release();
                return ValueTask.CompletedTask;
            }
        }
    }

    private sealed class TestAuthSession(
        ICredentialPersistence store,
        Func<TokenCredentials, CancellationToken, Task<TokenCredentials>> refresh)
        : AuthenticationSession(store, TimeSpan.FromSeconds(10))
    {
        protected override Task<TokenCredentials> RefreshCoreAsync(TokenCredentials credentials, CancellationToken cancellationToken) =>
            refresh(credentials, cancellationToken);

        protected override Task<bool> RevokeCoreAsync(TokenCredentials credentials, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        protected override AuthenticationFailure ClassifyTokenError(HttpStatusCode status, string? code, string? requestId) =>
            new(AuthenticationRecovery.RetryLater, code ?? "error", status, requestId);
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
