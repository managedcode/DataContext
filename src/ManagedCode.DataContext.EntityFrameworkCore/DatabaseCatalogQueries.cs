namespace ManagedCode.DataContext.EntityFrameworkCore;

internal static class DatabaseCatalogQueries
{
    internal const string PostgreSql = "Npgsql.EntityFrameworkCore.PostgreSQL";
    internal const string SqlServer = "Microsoft.EntityFrameworkCore.SqlServer";
    internal const string Sqlite = "Microsoft.EntityFrameworkCore.Sqlite";

    internal const string Selection = "/*data_context_selection*/";

    public static (string Query, string Schema, string Name) Columns(string provider) => provider switch
    {
        PostgreSql => (PostgreSqlColumns, "n.nspname", "c.relname"),
        SqlServer => (SqlServerColumns, "s.name", "o.name"),
        Sqlite => (SqliteColumns, "t.schema", "t.name"),
        _ => throw new NotSupportedException("The configured provider does not have a supported database catalog.")
    };

    public static (string Query, string Schema, string Name) ForeignKeys(string provider) => provider switch
    {
        PostgreSql => (PostgreSqlForeignKeys, "sn.nspname", "source.relname"),
        SqlServer => (SqlServerForeignKeys, "ss.name", "source.name"),
        Sqlite => (SqliteForeignKeys, "t.schema", "t.name"),
        _ => throw new NotSupportedException("The configured provider does not have a supported database catalog.")
    };

    private const string PostgreSqlColumns = """
        SELECT n.nspname, c.relname, c.relkind IN ('v', 'm'), a.attname,
               pg_catalog.format_type(a.atttypid, a.atttypmod), NOT a.attnotnull,
               COALESCE(pg_catalog.array_position(pk.conkey, a.attnum), 0),
               COALESCE(pg_catalog.cardinality(pk.conkey), 0)
        FROM pg_catalog.pg_class AS c
        JOIN pg_catalog.pg_namespace AS n ON n.oid = c.relnamespace
        JOIN pg_catalog.pg_attribute AS a ON a.attrelid = c.oid
        LEFT JOIN pg_catalog.pg_constraint AS pk ON pk.conrelid = c.oid AND pk.contype = 'p'
        WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f')
          AND n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
          AND a.attnum > 0 AND NOT a.attisdropped
          AND pg_catalog.has_schema_privilege(n.oid, 'USAGE')
          AND pg_catalog.has_column_privilege(c.oid, a.attnum, 'SELECT')
          AND /*data_context_selection*/
        ORDER BY n.nspname, c.relname, a.attnum
        """;

    private const string PostgreSqlForeignKeys = """
        SELECT sn.nspname, source.relname, fk.oid::text, pos.i, sa.attname, tn.nspname, target.relname, ta.attname
        FROM pg_catalog.pg_constraint AS fk
        JOIN pg_catalog.pg_class AS source ON source.oid = fk.conrelid
        JOIN pg_catalog.pg_namespace AS sn ON sn.oid = source.relnamespace
        JOIN pg_catalog.pg_class AS target ON target.oid = fk.confrelid
        JOIN pg_catalog.pg_namespace AS tn ON tn.oid = target.relnamespace
        CROSS JOIN LATERAL pg_catalog.generate_subscripts(fk.conkey, 1) AS pos(i)
        JOIN pg_catalog.pg_attribute AS sa ON sa.attrelid = source.oid AND sa.attnum = fk.conkey[pos.i]
        JOIN pg_catalog.pg_attribute AS ta ON ta.attrelid = target.oid AND ta.attnum = fk.confkey[pos.i]
        WHERE fk.contype = 'f' AND sn.nspname !~ '^pg_' AND sn.nspname <> 'information_schema'
          AND pg_catalog.has_schema_privilege(sn.oid, 'USAGE')
          AND pg_catalog.has_any_column_privilege(source.oid, 'SELECT')
          AND /*data_context_selection*/
        ORDER BY sn.nspname, source.relname, fk.oid, pos.i
        """;

    private const string SqlServerColumns = """
        SELECT s.name, o.name, CAST(CASE WHEN o.type = 'V' THEN 1 ELSE 0 END AS bit), c.name,
               CASE
                   WHEN t.is_user_defined = 1 THEN QUOTENAME(SCHEMA_NAME(t.schema_id)) + '.' + QUOTENAME(t.name)
                   WHEN t.name IN ('nvarchar', 'nchar') THEN t.name + '(' +
                       CASE WHEN c.max_length = -1 THEN 'max' ELSE CONVERT(varchar(8), c.max_length / 2) END + ')'
                   WHEN t.name IN ('varchar', 'char', 'binary', 'varbinary') THEN t.name + '(' +
                       CASE WHEN c.max_length = -1 THEN 'max' ELSE CONVERT(varchar(8), c.max_length) END + ')'
                   WHEN t.name IN ('decimal', 'numeric') THEN t.name + '(' +
                       CONVERT(varchar(8), c.precision) + ',' + CONVERT(varchar(8), c.scale) + ')'
                   ELSE t.name
               END AS store_type,
               c.is_nullable, COALESCE(CONVERT(int, ic.key_ordinal), 0),
               COALESCE(CONVERT(int, pk_columns.key_count), 0)
        FROM sys.objects AS o
        JOIN sys.schemas AS s ON s.schema_id = o.schema_id
        JOIN sys.columns AS c ON c.object_id = o.object_id
        JOIN sys.types AS t ON t.user_type_id = c.user_type_id
        LEFT JOIN sys.indexes AS pk ON pk.object_id = o.object_id AND pk.is_primary_key = 1
        LEFT JOIN sys.index_columns AS ic ON ic.object_id = o.object_id AND ic.index_id = pk.index_id AND ic.column_id = c.column_id
        OUTER APPLY (SELECT COUNT(*) AS key_count FROM sys.index_columns AS part
                     WHERE part.object_id = o.object_id AND part.index_id = pk.index_id AND part.key_ordinal > 0) AS pk_columns
        WHERE o.type IN ('U', 'V') AND o.is_ms_shipped = 0 AND c.is_hidden = 0
          AND HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(o.name), 'OBJECT', 'SELECT', c.name, 'COLUMN') = 1
          AND /*data_context_selection*/
        ORDER BY s.name, o.name, c.column_id
        """;

    private const string SqlServerForeignKeys = """
        SELECT ss.name, source.name, CONVERT(varchar(20), fk.constraint_object_id), fk.constraint_column_id,
               sc.name, ts.name, target.name, tc.name
        FROM sys.foreign_key_columns AS fk
        JOIN sys.tables AS source ON source.object_id = fk.parent_object_id
        JOIN sys.schemas AS ss ON ss.schema_id = source.schema_id
        JOIN sys.columns AS sc ON sc.object_id = source.object_id AND sc.column_id = fk.parent_column_id
        JOIN sys.tables AS target ON target.object_id = fk.referenced_object_id
        JOIN sys.schemas AS ts ON ts.schema_id = target.schema_id
        JOIN sys.columns AS tc ON tc.object_id = target.object_id AND tc.column_id = fk.referenced_column_id
        WHERE source.is_ms_shipped = 0 AND /*data_context_selection*/
        ORDER BY ss.name, source.name, fk.constraint_object_id, fk.constraint_column_id
        """;

    private const string SqliteColumns = """
        SELECT t.schema, t.name, t.type = 'view', c.name, c.type, c."notnull" = 0, c.pk,
               (SELECT COUNT(*) FROM pragma_table_xinfo(t.name, t.schema) AS part WHERE part.pk > 0)
        FROM pragma_table_list() AS t
        JOIN pragma_table_xinfo(t.name, t.schema) AS c
        WHERE t.schema = 'main' AND t.type IN ('table', 'view', 'virtual')
          AND t.name NOT GLOB 'sqlite_*' AND c.hidden <> 1
          AND /*data_context_selection*/
        ORDER BY t.schema, t.name, c.cid
        """;

    private const string SqliteForeignKeys = """
        SELECT t.schema, t.name, CAST(f.id AS TEXT), f.seq + 1, COALESCE(source.name, f."from"),
               parent.schema, parent.name, COALESCE(target.name, f."to")
        FROM pragma_table_list() AS t
        JOIN pragma_foreign_key_list(t.name, t.schema) AS f
        JOIN pragma_table_list() AS parent ON parent.schema = t.schema AND parent.name = f."table" COLLATE NOCASE
        LEFT JOIN pragma_table_xinfo(t.name, t.schema) AS source ON source.name = f."from" COLLATE NOCASE
        LEFT JOIN pragma_table_xinfo(parent.name, parent.schema) AS target ON target.name = f."to" COLLATE NOCASE
        WHERE t.schema = 'main' AND t.type = 'table' AND t.name NOT GLOB 'sqlite_*'
          AND /*data_context_selection*/
        ORDER BY t.schema, t.name, f.id, f.seq
        """;
}
