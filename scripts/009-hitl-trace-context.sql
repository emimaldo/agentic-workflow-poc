-- 009: trace context for HITL continuity (Chapter 5).
-- The W3C traceparent of the suspending request and of the operator's resume request, so the worker's execution
-- continues the original trace and links the resume. Trace identifiers, not PII; the rows stay under RLS (008).
USE AgenticPoC;
GO

IF COL_LENGTH(N'dbo.HitlSessions', N'SuspendTraceParent') IS NULL
    ALTER TABLE dbo.HitlSessions ADD SuspendTraceParent VARCHAR(55) NULL;
GO

IF COL_LENGTH(N'dbo.HitlSessions', N'ResumeTraceParent') IS NULL
    ALTER TABLE dbo.HitlSessions ADD ResumeTraceParent VARCHAR(55) NULL;
GO
