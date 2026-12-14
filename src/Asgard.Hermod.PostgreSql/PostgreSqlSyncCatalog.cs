namespace Asgard.Hermod.PostgreSql;

/// <summary>读取同一目录快照。签名保留独立索引、约束、触发器和字段属性，只有可还原的定义才能生成 DDL。</summary>
internal static class PostgreSqlSyncCatalog
{
    // 同步连接的 search_path 固定为 pg_catalog，用户对象总是带有明确的架构。
    internal const string Tables = """
        SELECT c.relname,
               ARRAY(SELECT a.attname::text FROM pg_constraint pk
                     CROSS JOIN LATERAL unnest(pk.conkey) WITH ORDINALITY k(num, ord)
                     JOIN pg_attribute a ON a.attrelid=pk.conrelid AND a.attnum=k.num
                     WHERE pk.conrelid=c.oid AND pk.contype='p' ORDER BY k.ord),
               ARRAY(SELECT 'CONSTRAINT '||quote_ident(k.conname)||' '||pg_get_constraintdef(k.oid)
                     FROM pg_constraint k WHERE k.conrelid=c.oid AND k.contype IN ('p','u') ORDER BY k.conname),
               jsonb_build_array(c.relkind, c.relpersistence, c.relispartition, c.relrowsecurity, c.relforcerowsecurity,
                 c.relreplident, c.reloptions, am.amname, ts.spcname, obj_description(c.oid,'pg_class'),
                 (SELECT jsonb_agg(jsonb_build_array(k.conname,pg_get_constraintdef(k.oid),obj_description(k.oid,'pg_constraint')) ORDER BY k.conname)
                  FROM pg_constraint k WHERE k.conrelid=c.oid AND k.contype<>'n'),
                 (SELECT jsonb_agg(jsonb_build_array(ic.relname,
                           replace(pg_get_indexdef(i.indexrelid),' ON '||c.oid::regclass::text||' USING ',' ON TABLE USING '),
                           i.indisvalid,i.indisclustered,ic.reloptions,its.spcname,obj_description(ic.oid,'pg_class')) ORDER BY ic.relname)
                  FROM pg_index i JOIN pg_class ic ON ic.oid=i.indexrelid LEFT JOIN pg_tablespace its ON its.oid=ic.reltablespace
                  WHERE i.indrelid=c.oid),
                 (SELECT jsonb_agg(jsonb_build_array(t.tgenabled,pg_get_triggerdef(t.oid)) ORDER BY t.tgname)
                  FROM pg_trigger t WHERE t.tgrelid=c.oid AND NOT t.tgisinternal),
                 (SELECT jsonb_agg(pg_get_ruledef(r.oid) ORDER BY r.rulename) FROM pg_rewrite r WHERE r.ev_class=c.oid),
                 (SELECT jsonb_agg(jsonb_build_array(p.polname,p.polcmd,p.polpermissive,p.polroles,
                          pg_get_expr(p.polqual,p.polrelid),pg_get_expr(p.polwithcheck,p.polrelid)) ORDER BY p.polname)
                  FROM pg_policy p WHERE p.polrelid=c.oid),
                 (SELECT jsonb_agg(i.inhparent::regclass::text ORDER BY i.inhseqno) FROM pg_inherits i WHERE i.inhrelid=c.oid),
                 EXISTS(SELECT FROM pg_inherits i WHERE i.inhparent=c.oid),
                 nullif(c.reloftype,0)::regtype::text, pg_get_partkeydef(c.oid), pg_get_expr(c.relpartbound,c.oid))::text,
               c.relkind='r' AND c.relpersistence='p' AND c.reloftype=0 AND NOT c.relispartition
                 AND NOT c.relrowsecurity AND NOT c.relforcerowsecurity AND NOT c.relhasrules
                 AND NOT EXISTS(SELECT FROM pg_inherits i WHERE i.inhrelid=c.oid OR i.inhparent=c.oid)
                 AND NOT EXISTS(SELECT FROM pg_trigger t WHERE t.tgrelid=c.oid AND NOT t.tgisinternal) AS ordinary,
               am.amname='heap' AND c.reltablespace=0 AND c.reloptions IS NULL AND c.relreplident='d'
                 AND obj_description(c.oid,'pg_class') IS NULL
                 AND NOT EXISTS(SELECT FROM pg_policy p WHERE p.polrelid=c.oid)
                 AND NOT EXISTS(SELECT FROM pg_constraint k WHERE k.conrelid=c.oid
                       AND (k.contype NOT IN ('n','p','u') OR obj_description(k.oid,'pg_constraint') IS NOT NULL))
                 AND NOT EXISTS(SELECT FROM pg_index i JOIN pg_class ic ON ic.oid=i.indexrelid
                       WHERE i.indrelid=c.oid AND (NOT EXISTS(SELECT FROM pg_constraint k WHERE k.conindid=i.indexrelid
                              AND k.conrelid=c.oid AND k.contype IN ('p','u')) OR NOT i.indisvalid OR i.indisclustered
                              OR ic.reloptions IS NOT NULL OR ic.reltablespace<>0 OR obj_description(ic.oid,'pg_class') IS NOT NULL)) AS can_create,
               NOT EXISTS(SELECT FROM pg_trigger t WHERE t.tgrelid=c.oid)
                 AND NOT EXISTS(SELECT FROM pg_constraint k WHERE k.conrelid=c.oid AND k.contype NOT IN ('n','p','u'))
                 AND NOT EXISTS(SELECT FROM pg_index i WHERE i.indrelid=c.oid AND (i.indexprs IS NOT NULL OR i.indpred IS NOT NULL)) AS can_write
        FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
        LEFT JOIN pg_am am ON am.oid=c.relam LEFT JOIN pg_tablespace ts ON ts.oid=c.reltablespace
        WHERE n.nspname=$1 AND c.relkind IN ('r','p','f') ORDER BY c.relname
        """;

    internal const string Columns = """
        SELECT c.relname, a.attname, format_type(a.atttypid,a.atttypmod), tn.nspname, t.typname,
               a.attnotnull, pg_get_expr(d.adbin,d.adrelid),
               a.attidentity::text, a.attgenerated::text, k.conname,
               jsonb_build_array(tn.nspname, format_type(a.atttypid,a.atttypmod), a.attnotnull,
                 pg_get_expr(d.adbin,d.adrelid), a.attidentity, a.attgenerated, a.attndims, a.attstorage,
                 coalesce(to_jsonb(a)->>'attcompression',''), a.attoptions, cn.nspname, col.collname,
                 col_description(c.oid,a.attnum),
                 CASE WHEN k.conname=c.relname::text||'_'||a.attname::text||'_not_null' THEN NULL ELSE k.conname END,
                 coalesce(k.convalidated,true), coalesce(k.connoinherit,false),
                 seq.signature)::text,
               a.attcollation=t.typcollation AND a.attstorage=t.typstorage AND a.attndims=0
                 AND coalesce(to_jsonb(a)->>'attcompression','')='' AND a.attoptions IS NULL
                 AND col_description(c.oid,a.attnum) IS NULL AND (k.oid IS NULL OR (k.convalidated AND NOT k.connoinherit)) AS simple,
               coalesce((to_jsonb(col)->>'collisdeterministic')::boolean,true), seq.options
        FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace
        JOIN pg_attribute a ON a.attrelid=c.oid AND a.attnum>0 AND NOT a.attisdropped
        JOIN pg_type t ON t.oid=a.atttypid JOIN pg_namespace tn ON tn.oid=t.typnamespace
        LEFT JOIN pg_attrdef d ON d.adrelid=c.oid AND d.adnum=a.attnum
        LEFT JOIN pg_collation col ON col.oid=a.attcollation LEFT JOIN pg_namespace cn ON cn.oid=col.collnamespace
        LEFT JOIN pg_constraint k ON k.conrelid=c.oid AND k.contype='n' AND a.attnum=ANY(k.conkey)
        LEFT JOIN LATERAL (
          SELECT jsonb_build_array(sc.relname,s.seqtypid::regtype::text,s.seqstart,s.seqincrement,s.seqmax,s.seqmin,
                       s.seqcache,s.seqcycle,obj_description(sc.oid,'pg_class')) AS signature,
                 CASE WHEN dep.deptype='i' AND s.seqtypid=a.atttypid AND sc.relnamespace=c.relnamespace
                      AND sc.relpersistence=c.relpersistence AND obj_description(sc.oid,'pg_class') IS NULL THEN
                    format('SEQUENCE NAME %I START WITH %s INCREMENT BY %s MINVALUE %s MAXVALUE %s CACHE %s %s',
                           sc.relname,s.seqstart,s.seqincrement,s.seqmin,s.seqmax,s.seqcache,
                           CASE WHEN s.seqcycle THEN 'CYCLE' ELSE 'NO CYCLE' END) END AS options
          FROM pg_depend dep JOIN pg_sequence s ON s.seqrelid=dep.objid JOIN pg_class sc ON sc.oid=s.seqrelid
          WHERE dep.refclassid='pg_class'::regclass AND dep.classid='pg_class'::regclass
            AND dep.refobjid=c.oid AND dep.refobjsubid=a.attnum AND dep.deptype IN ('a','i')
          LIMIT 1) seq ON true
        WHERE n.nspname=$1 AND c.relkind IN ('r','p','f') ORDER BY c.relname,a.attnum
        """;
}
