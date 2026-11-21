#if DEBUG || EMIT_DB_VALIDATORS
using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DnsServerCore.Data;
using JMW.Database.Sqlite.Abstractions;
using JMW.Database.Sqlite.Abstractions.Testing;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DnsServerCore.Tests.Data;

/// <summary>
/// Every generated command validator, run against an in-memory copy of its database with the migrations applied, so
/// a command that no longer fits the schema fails here.
/// </summary>
public sealed class CommandValidatorTests
{
    private const string ValidatorPrefix = "__Validate__";
    private const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly Assembly Server = typeof(DataStore).Assembly;

    /// <summary>Each validator as "Class.__Validate__Method", which names the command in the test's name.</summary>
    public static TheoryData<string> Validators =>
        [
            .. new DatabaseCommandValidatorDataSource<DataStore>()
                .Select(static row => (DatabaseCommandValidator)row[0])
                .Select(static validator => validator.Method.DeclaringType?.Name + "." + validator.Method.Name)
                .Order(StringComparer.Ordinal),
        ];

    [Theory]
    [MemberData(nameof(Validators))]
    public async Task TheCommand_FitsTheMigratedSchema(string validatorName)
    {
        MethodInfo method = Find(validatorName);
        DatabaseCommandValidator validate = method.CreateDelegate<DatabaseCommandValidator>();
        DatabaseName database = method.DeclaringType?.GetCustomAttribute<CommandDatabaseAttribute>()?.Database
            ?? throw new InvalidOperationException(
                method.DeclaringType?.Name + " has no [CommandDatabase], so its commands have no database."
            );

        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await using SqliteConnection connection =
            await new SqliteDataSource("Data Source=:memory:").OpenConnectionAsync(cancellationToken);
        await DataStore.MigrateAsync(connection, database, cancellationToken);

        await validate(connection, cancellationToken);
    }

    /// <summary>A command whose validator stopped being generated would drop out of the theory unseen.</summary>
    [Fact]
    public void EveryCommand_HasAValidator()
    {
        string[] commands =
        [
            .. Server.GetTypes()
                .SelectMany(static type => type.GetMethods(Statics))
                .Where(static method => method.GetCustomAttribute<DatabaseCommandAttribute>() is not null)
                .Select(static method => method.DeclaringType?.Name + "." + ValidatorPrefix + method.Name)
                .Order(StringComparer.Ordinal),
        ];

        Assert.NotEmpty(commands);
        Assert.Equal(commands, Validators.Select(static row => row.Data));
    }

    private static MethodInfo Find(string validatorName)
    {
        int dot = validatorName.IndexOf('.', StringComparison.Ordinal);
        string type = validatorName[..dot];
        string name = validatorName[(dot + 1)..];

        return Server.GetTypes()
            .Where(t => t.Name == type)
            .Select(t => t.GetMethod(name, Statics))
            .Single(static m => m is not null)
            ?? throw new InvalidOperationException("No validator " + validatorName + ".");
    }
}
#endif
