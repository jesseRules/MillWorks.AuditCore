SELECT i.name,COALESCE(s.leaf_insert_count,0),COALESCE(s.page_io_latch_wait_count,0),COALESCE(s.page_io_latch_wait_in_ms,0)
 FROM sys.indexes i LEFT JOIN sys.dm_db_index_operational_stats(DB_ID(),OBJECT_ID('audit.AuditEnvelopeIdentities'),NULL,NULL) s ON i.object_id=s.object_id AND i.index_id=s.index_id
 WHERE i.object_id=OBJECT_ID('audit.AuditEnvelopeIdentities') AND i.name='IX_AuditEnvelopeIdentities_TenantId';
 SELECT COALESCE(SUM(q.execution_count),0),COALESCE(SUM(q.total_elapsed_time),0) FROM sys.dm_exec_query_stats q
 CROSS APPLY sys.dm_exec_sql_text(q.sql_handle) t
 CROSS APPLY (SELECT SUBSTRING(t.text,q.statement_start_offset/2+1,(CASE WHEN q.statement_end_offset=-1 THEN DATALENGTH(t.text) ELSE q.statement_end_offset END-q.statement_start_offset)/2+1)) st(txt)
 WHERE EXISTS (SELECT 1 FROM sys.dm_exec_plan_attributes(q.plan_handle) a WHERE a.attribute='dbid' AND CONVERT(int,a.value)=DB_ID())
 AND CHARINDEX('INSERT INTO [audit].[AuditEnvelopeIdentities]',LTRIM(st.txt))=1;
