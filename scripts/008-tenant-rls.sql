-- 008: Row-Level Security on every tenant table (Chapter 4, 4.3).
-- IDbConnectionFactory pins TenantId and SystemScope in SESSION_CONTEXT, read-only, on every connection.
-- RLS is the second barrier: the repositories keep their own WHERE TenantId = @TenantId.
-- RLS filters sysadmin and db_owner too: scripts and manual queries must set the tenant first, e.g.
--   EXEC sys.sp_set_session_context @key = N'TenantId', @value = N'tenant-local';
-- Idempotent: the policy is dropped and recreated, so the predicate functions can be altered.
USE AgenticPoC;
GO

-- sqlcmd starts sessions with QUOTED_IDENTIFIER OFF; filtered indexes and RLS objects need it ON.
SET QUOTED_IDENTIFIER ON;
GO

IF SCHEMA_ID(N'rls') IS NULL
    EXEC (N'CREATE SCHEMA rls;');
GO

IF OBJECT_ID(N'rls.TenantIsolationPolicy', N'SP') IS NOT NULL
    DROP SECURITY POLICY rls.TenantIsolationPolicy;
GO

-- Rows of the connection's tenant only.
CREATE OR ALTER FUNCTION rls.fn_TenantPredicate(@TenantId NVARCHAR(100))
RETURNS TABLE
WITH SCHEMABINDING
AS
RETURN SELECT 1 AS Allowed
       WHERE @TenantId = CAST(SESSION_CONTEXT(N'TenantId') AS NVARCHAR(100));
GO

-- Rows of the connection's tenant, or any row for the HITL work-queue claim (the only cross-tenant query).
CREATE OR ALTER FUNCTION rls.fn_TenantOrHitlClaimPredicate(@TenantId NVARCHAR(100))
RETURNS TABLE
WITH SCHEMABINDING
AS
RETURN SELECT 1 AS Allowed
       WHERE @TenantId = CAST(SESSION_CONTEXT(N'TenantId') AS NVARCHAR(100))
          OR CAST(SESSION_CONTEXT(N'SystemScope') AS NVARCHAR(32)) = N'hitl-claim';
GO

CREATE SECURITY POLICY rls.TenantIsolationPolicy
    ADD FILTER PREDICATE rls.fn_TenantPredicate(TenantId) ON dbo.Accounts,
    ADD BLOCK PREDICATE rls.fn_TenantPredicate(TenantId) ON dbo.Accounts AFTER INSERT,
    ADD BLOCK PREDICATE rls.fn_TenantPredicate(TenantId) ON dbo.Accounts AFTER UPDATE,

    ADD FILTER PREDICATE rls.fn_TenantPredicate(TenantId) ON dbo.Transfers,
    ADD BLOCK PREDICATE rls.fn_TenantPredicate(TenantId) ON dbo.Transfers AFTER INSERT,
    ADD BLOCK PREDICATE rls.fn_TenantPredicate(TenantId) ON dbo.Transfers AFTER UPDATE,

    ADD FILTER PREDICATE rls.fn_TenantPredicate(TenantId) ON dbo.BlockedBeneficiaries,
    ADD BLOCK PREDICATE rls.fn_TenantPredicate(TenantId) ON dbo.BlockedBeneficiaries AFTER INSERT,
    ADD BLOCK PREDICATE rls.fn_TenantPredicate(TenantId) ON dbo.BlockedBeneficiaries AFTER UPDATE,

    ADD FILTER PREDICATE rls.fn_TenantPredicate(TenantId) ON dbo.AgentWorkflowStates,
    ADD BLOCK PREDICATE rls.fn_TenantPredicate(TenantId) ON dbo.AgentWorkflowStates AFTER INSERT,
    ADD BLOCK PREDICATE rls.fn_TenantPredicate(TenantId) ON dbo.AgentWorkflowStates AFTER UPDATE,

    -- The claim may read and update any tenant's session, but a new session is always the caller's tenant.
    ADD FILTER PREDICATE rls.fn_TenantOrHitlClaimPredicate(TenantId) ON dbo.HitlSessions,
    ADD BLOCK PREDICATE rls.fn_TenantOrHitlClaimPredicate(TenantId) ON dbo.HitlSessions AFTER UPDATE,
    ADD BLOCK PREDICATE rls.fn_TenantPredicate(TenantId) ON dbo.HitlSessions AFTER INSERT
    WITH (STATE = ON);
GO
