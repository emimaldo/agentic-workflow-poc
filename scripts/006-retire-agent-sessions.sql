-- 006: retire the legacy dbo.AgentSessions table (Chapter 4).
-- Nothing read or wrote it after Chapter 3: HITL state lives in dbo.HitlSessions, and the
-- workflow-state projection moves to dbo.AgentWorkflowStates (007).
USE AgenticPoC;
GO

DROP TABLE IF EXISTS dbo.AgentSessions;
GO
