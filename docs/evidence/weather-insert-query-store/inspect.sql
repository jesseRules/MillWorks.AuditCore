SET NOCOUNT ON;
-- IDs discovered from parameterized INSERT text and confirmed in retained showplan.
SELECT 'interval', r.plan_id, CONVERT(varchar(19),i.start_time,126), CONVERT(varchar(19),i.end_time,126),
       SUM(r.count_executions), SUM(r.count_executions*r.avg_duration)/SUM(r.count_executions)/1000.,
       SUM(r.count_executions*r.avg_cpu_time)/SUM(r.count_executions)/1000.,
       SUM(r.count_executions*r.avg_logical_io_reads)/SUM(r.count_executions)
FROM sys.query_store_runtime_stats r
JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id=r.runtime_stats_interval_id
WHERE r.execution_type=0 AND r.plan_id IN (62687,62688)
GROUP BY r.plan_id,i.start_time,i.end_time ORDER BY i.start_time,r.plan_id;

WITH XMLNAMESPACES(DEFAULT 'http://schemas.microsoft.com/sqlserver/2004/07/showplan')
SELECT DISTINCT 'target',p.plan_id,n.value('(@PhysicalOp)[1]','varchar(64)'),
       o.value('(@Table)[1]','varchar(100)'),o.value('(@Index)[1]','varchar(160)')
FROM sys.query_store_plan p CROSS APPLY(SELECT TRY_CAST(p.query_plan AS xml)) v(doc)
CROSS APPLY doc.nodes('//RelOp[ScalarInsert]') op(n) CROSS APPLY n.nodes('ScalarInsert/Object') t(o)
WHERE p.plan_id IN (61772,62634,62687,62688) ORDER BY p.plan_id,5;

WITH XMLNAMESPACES(DEFAULT 'http://schemas.microsoft.com/sqlserver/2004/07/showplan')
SELECT 'shape',p.plan_id, q.query_id,CONVERT(varchar(18),q.query_hash,1),
       RIGHT(n.value('(@StatementText)[1]','nvarchar(max)'),120)
FROM sys.query_store_plan p JOIN sys.query_store_query q ON q.query_id=p.query_id
CROSS APPLY(SELECT TRY_CAST(p.query_plan AS xml)) v(doc) CROSS APPLY doc.nodes('//StmtSimple[@StatementType="INSERT"]') s(n)
WHERE p.plan_id IN (61772,62634,62687,62688) ORDER BY p.plan_id;

SELECT 'aggregate',p.plan_id,MIN(i.start_time),MAX(i.end_time),SUM(r.count_executions),COUNT(DISTINCT r.runtime_stats_interval_id),
       SUM(r.avg_duration*r.count_executions)/SUM(r.count_executions)/1000.,
       SUM(r.avg_cpu_time*r.count_executions)/SUM(r.count_executions)/1000.,
       SUM(r.avg_logical_io_reads*r.count_executions)/SUM(r.count_executions)
FROM sys.query_store_plan p JOIN sys.query_store_runtime_stats r ON r.plan_id=p.plan_id AND r.execution_type=0
JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id=r.runtime_stats_interval_id
WHERE p.plan_id IN (61772,62634,62687,62688) GROUP BY p.plan_id;

SELECT 'payload_type',p.plan_id,CASE
 WHEN CHARINDEX('@p11 nvarchar(max)',t.query_sql_text)>0 THEN 'envelope nvarchar(max)'
 WHEN CHARINDEX('@p11 nvarchar(4000)',t.query_sql_text)>0 OR CHARINDEX('@p95 nvarchar(4000)',t.query_sql_text)>0 THEN 'envelope nvarchar(4000)'
 WHEN CHARINDEX('@p23 nvarchar(4000)',t.query_sql_text)>0 THEN 'content nvarchar(4000)' END
FROM sys.query_store_plan p JOIN sys.query_store_query q ON q.query_id=p.query_id
JOIN sys.query_store_query_text t ON t.query_text_id=q.query_text_id WHERE p.plan_id IN (61772,62634,62687,62688);

SELECT 'check',OBJECT_NAME(parent_object_id),name,definition
FROM sys.check_constraints
WHERE parent_object_id IN (OBJECT_ID('decmodels.TemporalForecastArtifacts'),OBJECT_ID('audit.AuditOutbox'));
WITH XMLNAMESPACES(DEFAULT 'http://schemas.microsoft.com/sqlserver/2004/07/showplan')
SELECT 'assert', n.value('(@ScalarString)[1]','nvarchar(1500)')
FROM sys.query_store_plan p CROSS APPLY (SELECT TRY_CAST(p.query_plan AS xml)) v(doc)
CROSS APPLY doc.nodes('//RelOp/Assert/Predicate/ScalarOperator') s(n) WHERE p.plan_id=62688;

SELECT 'wait_capture',wait_stats_capture_mode_desc FROM sys.database_query_store_options;
SELECT 'wait',plan_id,wait_category_desc,SUM(total_query_wait_time_ms)
FROM sys.query_store_wait_stats WHERE execution_type=0 AND plan_id IN (62687,62688)
GROUP BY plan_id,wait_category_desc HAVING SUM(total_query_wait_time_ms)>0 ORDER BY plan_id,4 DESC;
