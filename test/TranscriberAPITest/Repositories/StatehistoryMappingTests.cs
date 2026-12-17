using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using SIL.Transcriber.Data;
using SIL.Transcriber.Models;
using SIL.Transcriber.Services;
using Xunit;

namespace TranscriberAPI.Tests.Repositories;

public class StatehistoryMappingTests
{
    // Uses the real Npgsql provider so the SQL matches production. ToQueryString never opens a connection.
    private static AppDbContext CreateDbContext()
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=never-connected")
            .Options;

        return new AppDbContext(options, Mock.Of<ICurrentUserContext>(), new HttpContextAccessor(), LoggerFactory.Create(_ => { }));
    }

    [Fact]
    public void StatehistoryQuery_DoesNotSelectOfflineId()
    {
        using AppDbContext dbContext = CreateDbContext();

        string sql = dbContext.Statehistorys.ToQueryString();

        Assert.Contains("vwpassagestatehistoryemails", sql);
        Assert.Contains("stateupdated", sql);
        Assert.DoesNotContain("offlineid", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OtherModels_StillSelectOfflineId()
    {
        using AppDbContext dbContext = CreateDbContext();

        // The resources view and the passages table both have the column.
        Assert.Contains("offlineid", dbContext.Resources.ToQueryString());
        Assert.Contains("offlineid", dbContext.Passages.ToQueryString());
    }
}
