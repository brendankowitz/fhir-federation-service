using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using StackExchange.Redis;

namespace Ignixa.Federation.Api.Continuations;

/// <summary>Qualifies the physical server in the same execution as each adapter operation. A previous INFO, even on
/// the same multiplexer, cannot attest the server that handles a command after reconnect or a topology change.</summary>
[SuppressMessage("Performance", "CA1852:Seal internal types", Justification = "DispatchProxy generates a derived type.")]
[SuppressMessage("Performance", "CA1812:Avoid uninstantiated internal classes", Justification = "Constructed by DispatchProxy.Create.")]
internal class StockRedisDatabase : DispatchProxy
{
    // Missing fields fail closed. A promoted replica can be a lone master again; its secondary replication
    // offset records the previous history that could still be accepted for partial resynchronization.
    private const string GuardScript = """
        local info = redis.call('INFO', 'server', 'replication')
        local major = tonumber(info:match('\nredis_version:(%d+)%.%d+%.%d+\r\n'))
        if not major or major < 7 or not info:find('\nredis_mode:standalone\r\n', 1, true)
           or not info:find('\nrole:master\r\n', 1, true) or not info:find('\nconnected_slaves:0\r\n', 1, true)
           or not info:find('\nmaster_failover_state:no-failover\r\n', 1, true)
           or not info:find('\nsecond_repl_offset:-1\r\n', 1, true) then
            return redis.error_reply('ERR unsupported continuation store')
        end
        """;

    private IDatabase _database = null!;

    internal static IDatabase Guard(IDatabase database)
    {
        IDatabase proxy = Create<IDatabase, StockRedisDatabase>();
        ((StockRedisDatabase)(object)proxy)._database = database;
        return proxy;
    }

    // Only the adapter's four command shapes may cross this boundary. Never forward a newly added operation
    // unchecked. Dispatch directly to typed client methods so the adapter receives native Redis exceptions.
    protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (args is [string script, RedisKey[] keys, RedisValue[] values, CommandFlags flags])
        {
            return targetMethod?.Name switch
            {
                nameof(IDatabase.ScriptEvaluate) => _database.ScriptEvaluate(GuardScript + "\n" + script, keys, values, flags | CommandFlags.NoRedirect),
                nameof(IDatabase.ScriptEvaluateAsync) => _database.ScriptEvaluateAsync(GuardScript + "\n" + script, keys, values, flags | CommandFlags.NoRedirect),
                _ => throw Unsupported(),
            };
        }

        if (args is ["DEL", ICollection<object> { Count: 1 } arguments, CommandFlags delFlags] && arguments.Single() is RedisKey key)
        {
            const string delete = GuardScript + "\nreturn redis.call('DEL', KEYS[1])";
            return targetMethod?.Name switch
            {
                nameof(IDatabase.Execute) => _database.ScriptEvaluate(delete, [key], flags: delFlags | CommandFlags.NoRedirect),
                nameof(IDatabase.ExecuteAsync) => _database.ScriptEvaluateAsync(delete, [key], flags: delFlags | CommandFlags.NoRedirect),
                _ => throw Unsupported(),
            };
        }

        throw Unsupported();
    }

    private static NotSupportedException Unsupported() => new("Unsupported stock continuation command.");
}
