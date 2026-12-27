using System.Security.Cryptography;
using Jornal.Workflow.Desktop;
using Jornal.Workflow.Infrastructure;
using Jornal.Workflow.Server;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace Jornal.Workflow.Tests;

public sealed class WorkflowOfficeSessionTests
{
    [Fact]
    public void StorageTokensHaveNoCalendarExpiryAndLegacyTokensKeepTheirOriginalExpiry()
    {
        var provider = new EphemeralDataProtectionProvider();
        var adminKey = RandomNumberGenerator.GetBytes(64);
        var sessions = new OfficeWorkSessions(provider, adminKey);
        var database = Guid.NewGuid();
        var token = sessions.CreateStorage(database);
        var protector = provider.CreateProtector("JournalWorkflowOfficeServer.WorkSession.v1",
            Convert.ToHexString(SHA256.HashData(adminKey))).ToTimeLimitedDataProtector();

        Assert.True(WorkflowOfficeConnection.IsStorageToken(token));
        Assert.True(sessions.TryReadStorage(token, out var databaseFromToken));
        Assert.Equal(database, databaseFromToken);
        protector.Unprotect(token["storage.".Length..], out var expiresAt);
        Assert.Equal(DateTimeOffset.MaxValue, expiresAt);

        var legacyToken = "storage." + protector.Protect(database.ToString("N"), TimeSpan.FromDays(30));
        Assert.True(sessions.TryReadStorage(legacyToken, out _));
        var expiredToken = "storage." + protector.Protect(database.ToString("N"), DateTimeOffset.UtcNow.AddDays(-1));
        Assert.False(sessions.TryReadStorage(expiredToken, out _));
        var afterKeyChange = new OfficeWorkSessions(provider, RandomNumberGenerator.GetBytes(64));
        Assert.False(afterKeyChange.TryReadStorage(token, out _));
    }

    [Fact]
    public async Task OfficeServerReadDoesNotRequestSchemaMigration()
    {
        var memory = new MemoryMdb { Book = WorkflowTestData.CreateWorkspace() };
        var path = Path.Combine(Path.GetTempPath(), "synthetic-office-settings.mdb");
        var store = WorkflowMdbStore.OpenOnOfficeServer(path, memory);
        await store.ReadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new[] { WorkflowAccessOperation.ReadOrders, WorkflowAccessOperation.Read }, memory.Requests.Select(r => r.Operation));
        Assert.All(memory.Requests, r =>
        {
            Assert.True(r.OfficeSchema6);
            Assert.True(r.SupportsProjectInclusion);
        });
    }
}
