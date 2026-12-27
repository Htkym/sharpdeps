namespace SharpDeps.Index;

internal static class ArchitectureChecker
{
    internal static IEnumerable<string> Check(IndexReader reader, HashSet<string> checks, string prefix, string[] excluded, CancellationToken token)
    {
        if (checks.Contains("cycles"))
            foreach (var cycle in reader.ReadCycles(token))
            {
                token.ThrowIfCancellationRequested();
                var diagnostic = cycle.Project ? "cycle_project" : "cycle_namespace";
                yield return $"{diagnostic} {string.Join(" -> ", cycle.Witness)}; cut {cycle.Evidence}";
            }
        if (checks.Contains("di"))
            foreach (var issue in Dependencies(reader, token)) yield return issue;
        if (checks.Contains("routes"))
            foreach (var issue in Routes(reader, prefix, excluded, token)) yield return issue;
    }

    private static IEnumerable<string> Routes(IndexReader reader, string prefix, string[] excluded, CancellationToken token)
    {
        using var command = reader.Command("""
            SELECT s.kind,s.full_name,s.sid,f.path,s.start_line
            FROM symbols s JOIN all_files f USING(file_id)
            WHERE s.is_test=0 AND instr(f.path,$prefix)=1
              AND (s.kind=12 OR (s.kind BETWEEN 1 AND 5 AND s.sid IN (SELECT dst_sid FROM edges WHERE kind_id=23)))
              AND s.sid NOT IN (SELECT dst_sid FROM edges WHERE kind_id IN (16,17))
            ORDER BY f.path,s.start_line,s.sid
            """, ("$prefix",prefix));
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            if (excluded.Any(p => rows.GetString(3).StartsWith(p, StringComparison.Ordinal))) continue;
            var diagnostic = rows.GetInt32(0) == 12 ? "unlinked_route" : "unlinked_options";
            yield return $"{diagnostic} {rows.GetString(1)} [#{rows.GetInt32(2)}] at {rows.GetString(3)}:{rows.GetInt32(4)}";
        }
    }

    private static IEnumerable<string> Dependencies(IndexReader reader, CancellationToken token)
    {
        using var command = reader.Command("""
            WITH registrations AS MATERIALIZED (
                SELECT e.* FROM edges e
                JOIN symbols service ON service.sid=e.src_sid AND service.is_test=0
                JOIN symbols impl ON impl.sid=e.dst_sid AND impl.is_test=0
                WHERE e.kind_id BETWEEN 6 AND 10),
            owners AS (
                SELECT dst_sid AS owner,max(kind_id IN (7,9)) AS singleton FROM registrations GROUP BY dst_sid),
            services AS (
                SELECT src_sid AS service,max(kind_id)=6 AS scoped,site_file_id,first_line
                FROM registrations GROUP BY src_sid),
            constructors AS (
                SELECT owner,m.sid,m.signature FROM owners
                JOIN edges e ON e.src_sid=owner AND e.kind_id=20
                JOIN symbols m ON m.sid=e.dst_sid AND m.name='.ctor'),
            dependencies AS (
                SELECT owner,e.dst_sid,e.kind_id,e.site_file_id,e.first_line
                FROM owners JOIN edges e ON e.src_sid=owner AND e.kind_id=15
                UNION ALL
                SELECT owner,e.dst_sid,e.kind_id,e.site_file_id,e.first_line
                FROM constructors c JOIN edges e ON e.src_sid=c.sid AND e.kind_id=21),
            factories AS (
                SELECT owner FROM constructors WHERE instr(signature,'Microsoft.Extensions.DependencyInjection.IServiceScopeFactory')>0
                UNION SELECT owner FROM dependencies d JOIN symbols m ON m.sid=d.dst_sid WHERE m.name='IServiceScopeFactory')
            SELECT impl.full_name,impl.sid,dep.full_name,dep.sid,s.service IS NULL,f.path,
                   coalesce(s.first_line,d.first_line)
            FROM dependencies d JOIN owners USING(owner)
            JOIN symbols impl ON impl.sid=owner JOIN symbols dep ON dep.sid=d.dst_sid AND dep.is_test=0
            LEFT JOIN services s ON s.service=d.dst_sid
            JOIN all_files f ON f.file_id=coalesce(s.site_file_id,d.site_file_id)
            WHERE (singleton AND s.scoped AND owner NOT IN (SELECT owner FROM factories))
               OR (d.kind_id=15 AND dep.kind=1 AND s.service IS NULL
                   AND dep.full_name NOT GLOB 'System.*' AND dep.full_name NOT GLOB 'Microsoft.*')
            GROUP BY impl.sid,dep.sid ORDER BY impl.full_name,dep.full_name,impl.sid,dep.sid
            """);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var owner = $"{rows.GetString(0)} [#{rows.GetInt32(1)}]";
            var dependency = $"{rows.GetString(2)} [#{rows.GetInt32(3)}]";
            var site = $"{rows.GetString(5)}:{rows.GetInt32(6)}";
            yield return rows.GetBoolean(4)
                ? $"di_unregistered_interface Unregistered interface {dependency} injected at {site}"
                : $"di_captive_dependency Singleton {owner} captures Scoped {dependency} (registered at {site})";
        }
    }
}
