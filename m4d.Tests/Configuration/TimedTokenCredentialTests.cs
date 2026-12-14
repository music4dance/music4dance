using Azure.Core;

using m4d.Configuration;

using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

using Moq;

namespace m4d.Tests.Configuration;

[TestClass]
[DoNotParallelize] // NoLoggerYet_FallsBackToTheConsole swaps the process-wide Console.Out
public class TimedTokenCredentialTests
{
    private const string SearchScope = "https://search.azure.com/.default";

    private static readonly TokenRequestContext SearchRequest = new([SearchScope]);

    private static readonly DateTimeOffset Expiry = new(2026, 12, 15, 2, 0, 0, TimeSpan.Zero);

    private static AccessToken Token(DateTimeOffset expiresOn) =>
        new("secret-token-value", expiresOn, Expiry.AddHours(-12), "Bearer");

    private sealed class FakeCredential(params AccessToken[] tokens) : TokenCredential
    {
        private int _next;

        private AccessToken Next() => tokens[Math.Min(_next++, tokens.Length - 1)];

        public override AccessToken GetToken(TokenRequestContext requestContext,
            CancellationToken cancellationToken) => Next();

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext,
            CancellationToken cancellationToken) => new(Next());
    }

    private sealed class FailingCredential(Exception failure) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext,
            CancellationToken cancellationToken) => throw failure;

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext,
            CancellationToken cancellationToken) => throw failure;
    }

    private sealed class CapturingLogger
    {
        private readonly Mock<ILogger> _mock = new();

        public ILogger Object => _mock.Object;

        public List<(LogLevel Level, string Message, Exception Exception)> Entries =>
        [
            .. _mock.Invocations
                .Where(i => i.Method.Name == nameof(ILogger.Log))
                .Select(i => (i.Arguments[0] is LogLevel level ? level : LogLevel.None,
                    $"{i.Arguments[2]}", (i.Arguments[3] as Exception)!)),
        ];
    }

    private static (TimedTokenCredential, CapturingLogger) Timed(TokenCredential inner,
        TimeSpan? slowThreshold = null)
    {
        var logger = new CapturingLogger();
        return (new TimedTokenCredential(inner, () => logger.Object,
            slowThreshold ?? TimeSpan.FromMinutes(1)), logger);
    }

    [TestMethod]
    public async Task FirstToken_IsLoggedAsNew()
    {
        var (credential, logger) = Timed(new FakeCredential(Token(Expiry)));

        var token = await credential.GetTokenAsync(SearchRequest, CancellationToken.None);

        Assert.AreEqual("secret-token-value", token.Token);
        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        StringAssert.Contains(entry.Message, SearchScope);
        StringAssert.Contains(entry.Message, "(new token)");
        StringAssert.Contains(entry.Message, "expires 2026-12-15 02:00:00Z");
        StringAssert.Contains(entry.Message, "refresh on 2026-12-14 14:00:00Z");
    }

    [TestMethod]
    public async Task SameTokenAgain_FastCall_IsNotLogged()
    {
        var (credential, logger) = Timed(new FakeCredential(Token(Expiry), Token(Expiry)));

        _ = await credential.GetTokenAsync(SearchRequest, CancellationToken.None);
        _ = await credential.GetTokenAsync(SearchRequest, CancellationToken.None);

        Assert.HasCount(1, logger.Entries);
    }

    [TestMethod]
    public async Task RefreshedToken_IsLoggedWithThePreviousExpiry()
    {
        var later = Expiry.AddHours(13);
        var (credential, logger) = Timed(new FakeCredential(Token(Expiry), Token(later)));

        _ = await credential.GetTokenAsync(SearchRequest, CancellationToken.None);
        _ = credential.GetToken(SearchRequest, CancellationToken.None);

        var entry = logger.Entries.Last();
        StringAssert.Contains(entry.Message, "(new token)");
        StringAssert.Contains(entry.Message, "expires 2026-12-15 15:00:00Z");
        StringAssert.Contains(entry.Message, "previous expiry 2026-12-15 02:00:00Z");
    }

    [TestMethod]
    public async Task EachScope_IsTrackedSeparately()
    {
        var (credential, logger) = Timed(new FakeCredential(Token(Expiry)));

        _ = await credential.GetTokenAsync(SearchRequest, CancellationToken.None);
        _ = await credential.GetTokenAsync(
            new TokenRequestContext(["https://storage.azure.com/.default"]), CancellationToken.None);

        Assert.HasCount(2, logger.Entries);
    }

    [TestMethod]
    public async Task SlowCall_IsLoggedEvenForTheSameToken()
    {
        var (credential, logger) = Timed(new FakeCredential(Token(Expiry)), TimeSpan.Zero);

        _ = await credential.GetTokenAsync(SearchRequest, CancellationToken.None);
        _ = await credential.GetTokenAsync(SearchRequest, CancellationToken.None);

        Assert.HasCount(2, logger.Entries);
        StringAssert.Contains(logger.Entries[0].Message, "(new token, slow)");
        StringAssert.Contains(logger.Entries[1].Message, "(slow)");
    }

    [TestMethod]
    public async Task Failure_IsLoggedAndRethrown()
    {
        var failure = new InvalidOperationException("identity endpoint unavailable");
        var (credential, logger) = Timed(new FailingCredential(failure));

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await credential.GetTokenAsync(SearchRequest, CancellationToken.None));

        Assert.AreSame(failure, thrown);
        var entry = logger.Entries.Single();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        StringAssert.Contains(entry.Message, "failed after");
        Assert.AreSame(failure, entry.Exception);
    }

    [TestMethod]
    public async Task Cancellation_IsRethrownWithoutAWarning()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var (credential, logger) = Timed(new FailingCredential(new OperationCanceledException(cancelled.Token)));

        _ = await Assert.ThrowsExactlyAsync<OperationCanceledException>(
            async () => await credential.GetTokenAsync(SearchRequest, cancelled.Token));

        Assert.IsEmpty(logger.Entries);
    }

    [TestMethod]
    public async Task LoggerThatThrows_StillReturnsTheToken()
    {
        var credential = new TimedTokenCredential(new FakeCredential(Token(Expiry)),
            () => throw new ObjectDisposedException("LoggerFactory"));

        var token = await credential.GetTokenAsync(SearchRequest, CancellationToken.None);

        Assert.AreEqual("secret-token-value", token.Token);
    }

    [TestMethod]
    public async Task LoggerThatThrows_KeepsTheOriginalFailure()
    {
        var failure = new InvalidOperationException("identity endpoint unavailable");
        var credential = new TimedTokenCredential(new FailingCredential(failure),
            () => throw new ObjectDisposedException("LoggerFactory"));

        var thrown = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            async () => await credential.GetTokenAsync(SearchRequest, CancellationToken.None));

        Assert.AreSame(failure, thrown);
    }

    [TestMethod]
    public async Task SameScopes_OtherTenant_IsTrackedSeparately()
    {
        var (credential, logger) = Timed(new FakeCredential(Token(Expiry), Token(Expiry.AddHours(1)),
            Token(Expiry), Token(Expiry.AddHours(1))));
        var otherTenant = new TokenRequestContext([SearchScope], tenantId: "other-tenant");

        _ = await credential.GetTokenAsync(SearchRequest, CancellationToken.None);
        _ = await credential.GetTokenAsync(otherTenant, CancellationToken.None);
        _ = await credential.GetTokenAsync(SearchRequest, CancellationToken.None);
        _ = await credential.GetTokenAsync(otherTenant, CancellationToken.None);

        Assert.HasCount(2, logger.Entries);
    }

    [TestMethod]
    public async Task TokenValue_IsNeverLogged()
    {
        var (credential, logger) = Timed(new FakeCredential(Token(Expiry)), TimeSpan.Zero);

        _ = await credential.GetTokenAsync(SearchRequest, CancellationToken.None);

        Assert.IsFalse(logger.Entries.Any(e => e.Message.Contains("secret-token-value")));
    }

    [TestMethod]
    public async Task NoLoggerYet_FallsBackToTheConsole()
    {
        var credential = new TimedTokenCredential(new FakeCredential(Token(Expiry)), () => null);
        var console = new StringWriter();
        var original = Console.Out;
        Console.SetOut(console);
        try
        {
            _ = await credential.GetTokenAsync(SearchRequest, CancellationToken.None);
        }
        finally
        {
            Console.SetOut(original);
        }

        StringAssert.Contains(console.ToString(), $"[Azure] Token for {SearchScope}");
    }
}
