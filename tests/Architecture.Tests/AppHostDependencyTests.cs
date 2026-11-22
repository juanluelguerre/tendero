using System.Text.RegularExpressions;
using Xunit;

namespace ElGuerre.Tendero.Architecture.Tests;

/// <summary>
/// The AppHost's dependency edges say what the projects really need, both ways.
///
/// Two mistakes in four lines of orchestration, on 2026-08-30 and 08-31, and each
/// was invisible to the build and to every test because neither is a code defect:
///
/// - A dependency that exists and is not declared kills. The worker was handed
///   Elasticsearch's connection string with no <c>WaitFor</c>; its startup worker
///   creates the indexes while the host starts, threw against a node still booting,
///   and the process died without a retry. The API had the same omission a day
///   later, one resource to the left: healthy, and its first search refused.
/// - A dependency that does not exist deadlocks. The worker was given
///   <c>WaitFor(api)</c> to tidy the dashboard; it never talks to the API, and it
///   sat in Waiting with the outbox undrained.
///
/// The rule the first half gives: <b>a connection string is the declaration of a
/// dependency</b>, so the statement that hands one waits for the same resource.
/// The deliberate exceptions are the optional layers (Qdrant, the models), handed
/// over in their own statements behind a switch and referenced without waiting, so
/// that a missing one degrades search instead of refusing to start (invariant 8).
/// They never come through <c>ConnectionStrings__</c> nor through the database.
///
/// A text check, like <see cref="SeedFileWiringTests"/> and for its reason: the
/// AppHost is a top-level program, and Aspire.Hosting.Testing would be a new
/// dependency for a handful of assertions.
/// </summary>
public sealed class AppHostDependencyTests
{
    [Fact]
    public void A_connection_string_handed_to_a_project_is_waited_for_in_the_same_statement()
    {
        var statements = Statements(AppHost());

        var handed = statements
            .SelectMany(statement => Regex.Matches(statement, @"WithEnvironment\(""ConnectionStrings__(?<name>\w+)""")
                .Select(match => (Statement: statement, Resource: match.Groups["name"].Value)))
            .Concat(statements
                .Where(statement => statement.Contains(".WithReference(database)", StringComparison.Ordinal))
                .Select(statement => (Statement: statement, Resource: "database")))
            .ToArray();

        Assert.True(handed.Length >= 4,
            $"Only {handed.Length} connection strings found (the API and the worker hand two each); the check would prove little.");

        var unwaited = handed
            .Where(pair => !pair.Statement.Contains($".WaitFor({pair.Resource})", StringComparison.Ordinal))
            .Select(pair => $"{Declared(pair.Statement)} → {pair.Resource}")
            .ToArray();

        Assert.True(unwaited.Length == 0,
            $"""
             src/AppHost/AppHost.cs hands a connection string without waiting for it: {string.Join(", ", unwaited)}.

             A project started before the store it needs answers healthy and fails
             its first request, or throws in a hosted service and dies without a
             retry. Add .WaitFor(<resource>) beside the connection string. If the
             dependency is optional, hand it in its own statement behind its switch,
             as the vector layer is, so that its absence degrades instead.
             """);
    }

    [Fact]
    public void The_worker_does_not_wait_for_the_api_it_never_calls()
    {
        var workers = Statements(AppHost())
            .Where(statement => Declared(statement) == "workers")
            .ToArray();

        Assert.NotEmpty(workers);

        var invented = workers.Where(statement => statement.Contains(".WaitFor(api)", StringComparison.Ordinal)).ToArray();

        Assert.True(invented.Length == 0,
            """
            The worker waits for the API. It reads Postgres and Elasticsearch and
            never calls the API, so the edge is invented: on 2026-08-30 it left the
            worker in Waiting and the outbox undrained. Declare the edges a project
            has, not the ones that tidy the dashboard.
            """);
    }

    /// <summary>
    /// The AppHost without its line comments, cut into statements at each <c>;</c>.
    /// A <c>//</c> after a colon is a URL inside a string, not a comment.
    /// </summary>
    private static string[] Statements(string appHost) =>
        Regex.Replace(appHost, @"(?<!:)//[^\r\n]*", string.Empty)
            .Split(';')
            .Select(statement => statement.Trim())
            .Where(statement => statement.Length > 0)
            .ToArray();

    /// <summary>
    /// The resource a statement declares (<c>var api = …</c>) or extends
    /// (<c>api.With…</c>, also behind an <c>if</c> or after a block's brace).
    /// </summary>
    private static string Declared(string statement) =>
        Regex.Match(statement, @"var\s+(?<name>\w+)\s*=|(?<name>\w+)\s*\.\s*(?:With|WaitFor)").Groups["name"].Value;

    private static string AppHost() =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "AppHost", "AppHost.cs"));

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Tendero.slnx")))
            directory = directory.Parent;

        return directory?.FullName
            ?? throw new InvalidOperationException("Could not find Tendero.slnx above the test's output directory.");
    }
}
