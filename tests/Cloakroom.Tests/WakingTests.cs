using System.Reflection;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Cloakroom.Tests;

public class WakingTests
{
    // SqlException has no public constructor, so build one the way SqlClient does.
    private static SqlException Sql(int number, string message = "boom")
    {
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var errorCtor = typeof(SqlError).GetConstructors(flags).OrderByDescending(c => c.GetParameters().Length).First();
        var args = errorCtor.GetParameters().Select(p => p.Name switch
        {
            "infoNumber" => (object?)number,
            "errorMessage" => message,
            "server" or "procedure" => "",
            _ => p.HasDefaultValue ? p.DefaultValue : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null,
        }).ToArray();
        var error = (SqlError)errorCtor.Invoke(args);
        var errors = (SqlErrorCollection)typeof(SqlErrorCollection).GetConstructors(flags).First().Invoke([]);
        typeof(SqlErrorCollection).GetMethod("Add", flags)!.Invoke(errors, [error]);
        var create = typeof(SqlException).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m.Name == "CreateException").OrderBy(m => m.GetParameters().Length).First();
        var createArgs = create.GetParameters().Select(p => p.ParameterType == typeof(SqlErrorCollection) ? errors
            : p.ParameterType == typeof(string) ? "16.0" : p.HasDefaultValue ? p.DefaultValue : null).ToArray();
        return (SqlException)create.Invoke(null, createArgs)!;
    }

    [Theory]
    [InlineData(40613)]
    [InlineData(40197)]
    [InlineData(40501)]
    [InlineData(49918)]
    [InlineData(49920)]
    [InlineData(4060)]
    [InlineData(233)]
    [InlineData(10928)]
    [InlineData(-2)]
    public void Resuming_and_throttled_databases_count_as_waking_even_when_ef_wraps_them(int number)
    {
        Assert.True(Waking.IsDatabaseWaking(Sql(number)));
        Assert.True(Waking.IsDatabaseWaking(new RetryLimitExceededException("gave up", Sql(number))));
        Assert.True(Waking.IsDatabaseWaking(new DbUpdateException("save failed", Sql(number))));
    }

    [Fact]
    public void Not_currently_available_counts_as_waking_whatever_its_number()
    {
        Assert.True(Waking.IsDatabaseWaking(Sql(50000, "Database 'cloakroomdb' on server 'x' is not currently available. Please retry the connection later.")));
    }

    [Fact]
    public void Real_failures_stay_errors()
    {
        Assert.False(Waking.IsDatabaseWaking(Sql(2627, "Violation of UNIQUE KEY constraint")));
        Assert.False(Waking.IsDatabaseWaking(Sql(207, "Invalid column name")));
        Assert.False(Waking.IsDatabaseWaking(new InvalidOperationException("nope")));
    }

    [Fact]
    public async Task A_waking_database_answers_503_with_retry_after_and_a_code_the_web_app_retries()
    {
        var app = new ApplicationBuilder(new ServiceCollection().BuildServiceProvider());
        app.UseWakingResponses();
        app.Run(_ => throw new RetryLimitExceededException("gave up", Sql(40613)));
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await app.Build()(context);

        Assert.Equal(503, context.Response.StatusCode);
        Assert.Equal("5", context.Response.Headers.RetryAfter.ToString());
        context.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(context.Response.Body, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("waking-up", body.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Other_exceptions_pass_through()
    {
        var app = new ApplicationBuilder(new ServiceCollection().BuildServiceProvider());
        app.UseWakingResponses();
        app.Run(_ => throw new InvalidOperationException("bug"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.Build()(new DefaultHttpContext()));
    }
}
