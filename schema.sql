CREATE DATABASE AgenticPoC;
GO

USE AgenticPoC;
GO

-- sqlcmd starts sessions with QUOTED_IDENTIFIER OFF; filtered indexes and RLS objects need it ON.
SET QUOTED_IDENTIFIER ON;
GO

CREATE TABLE dbo.HitlSessions (
    SessionId UNIQUEIDENTIFIER NOT NULL,
    TenantId NVARCHAR(100) NOT NULL,
    Reason NVARCHAR(500) NOT NULL,
    SerializedContext NVARCHAR(MAX) NOT NULL,
    Status NVARCHAR(32) NOT NULL,
    SuspendedAt DATETIMEOFFSET NOT NULL,
    ExecutionAttempts INT NOT NULL CONSTRAINT DF_HitlSessions_ExecutionAttempts DEFAULT 0,
    ProcessingStartedAt DATETIMEOFFSET NULL,
    ResolvedBy NVARCHAR(200) NULL,
    ResolvedAt DATETIMEOFFSET NULL,
    InvalidationReason NVARCHAR(200) NULL,
    -- W3C traceparent of the suspending and of the resume request (Chapter 5, see scripts/009).
    SuspendTraceParent VARCHAR(55) NULL,
    ResumeTraceParent VARCHAR(55) NULL,
    -- Per-tenant key: session ids chosen by one tenant can never collide with another tenant's.
    CONSTRAINT PK_HitlSessions PRIMARY KEY (TenantId, SessionId)
);
GO

CREATE INDEX IX_HitlSessions_WorkQueue
    ON dbo.HitlSessions (Status, SuspendedAt)
    INCLUDE (TenantId, ExecutionAttempts, ProcessingStartedAt);
GO

CREATE TABLE dbo.Accounts (
    TenantId NVARCHAR(100) NOT NULL,
    AccountId NVARCHAR(64) NOT NULL,
    Currency CHAR(3) NOT NULL,
    Balance DECIMAL(19, 4) NOT NULL,
    IsFrozen BIT NOT NULL CONSTRAINT DF_Accounts_IsFrozen DEFAULT 0,
    CONSTRAINT PK_Accounts PRIMARY KEY (TenantId, AccountId),
    CONSTRAINT CK_Accounts_Balance_NonNegative CHECK (Balance >= 0)
);
GO

CREATE TABLE dbo.Transfers (
    TenantId NVARCHAR(100) NOT NULL,
    OperationId UNIQUEIDENTIFIER NOT NULL,
    SourceAccountId NVARCHAR(64) NOT NULL,
    DestinationAccount NVARCHAR(34) NOT NULL,
    Amount DECIMAL(19, 4) NOT NULL,
    Currency CHAR(3) NOT NULL,
    ExecutedAt DATETIMEOFFSET NOT NULL,
    CONSTRAINT PK_Transfers PRIMARY KEY (TenantId, OperationId),
    CONSTRAINT FK_Transfers_Accounts FOREIGN KEY (TenantId, SourceAccountId)
        REFERENCES dbo.Accounts (TenantId, AccountId),
    CONSTRAINT CK_Transfers_Amount_Positive CHECK (Amount > 0)
);
GO

CREATE INDEX IX_Transfers_DailyDebits
    ON dbo.Transfers (TenantId, SourceAccountId, ExecutedAt)
    INCLUDE (Amount);
GO

CREATE TABLE dbo.BlockedBeneficiaries (
    TenantId NVARCHAR(100) NOT NULL,
    Iban NVARCHAR(34) NOT NULL,
    Reason NVARCHAR(200) NULL,
    BlockedAt DATETIMEOFFSET NOT NULL,
    CONSTRAINT PK_BlockedBeneficiaries PRIMARY KEY (TenantId, Iban)
);
GO

-- Chapter 4: workflow-state projection and its dead letter queue (see scripts/007).
IF OBJECT_ID(N'dbo.AgentWorkflowStates', N'U') IS NULL
CREATE TABLE dbo.AgentWorkflowStates (
    TenantId NVARCHAR(100) NOT NULL,
    SessionId UNIQUEIDENTIFIER NOT NULL,
    Stage NVARCHAR(32) NOT NULL,
    Generation INT NOT NULL,
    OutcomeCode NVARCHAR(64) NULL,
    -- The validated command; never the prompt or raw model output.
    ContextJson NVARCHAR(MAX) NULL,
    -- Producer clock (TimeProvider): breaks ties within a generation.
    OccurredAt DATETIMEOFFSET NOT NULL,
    -- SQL clock: when the drain worker wrote the row.
    UpdatedAt DATETIMEOFFSET NOT NULL,
    CONSTRAINT PK_AgentWorkflowStates PRIMARY KEY (TenantId, SessionId),
    CONSTRAINT CK_AgentWorkflowStates_Generation CHECK (Generation BETWEEN 1 AND 4),
    CONSTRAINT CK_AgentWorkflowStates_ContextJson CHECK (ContextJson IS NULL OR ISJSON(ContextJson) = 1)
);
GO

IF SCHEMA_ID(N'dlq') IS NULL
    EXEC (N'CREATE SCHEMA dlq;');
GO

-- No primary key per session on purpose: the same session can fail more than once.
IF OBJECT_ID(N'dlq.AgentStateDeadLetters', N'U') IS NULL
CREATE TABLE dlq.AgentStateDeadLetters (
    DeadLetterId BIGINT IDENTITY NOT NULL CONSTRAINT PK_AgentStateDeadLetters PRIMARY KEY,
    TenantId NVARCHAR(100) NOT NULL,
    SessionId UNIQUEIDENTIFIER NOT NULL,
    Generation INT NOT NULL,
    -- AgentStatePayload serialized as JSON.
    Payload NVARCHAR(MAX) NOT NULL,
    -- Exception type and SQL error number only; never the message.
    ErrorKind NVARCHAR(64) NOT NULL,
    ErrorNumber INT NULL,
    Attempts INT NOT NULL,
    FailedAt DATETIMEOFFSET NOT NULL,
    ReplayedAt DATETIMEOFFSET NULL,
    CONSTRAINT CK_AgentStateDeadLetters_Payload CHECK (ISJSON(Payload) = 1)
);
GO

IF NOT EXISTS (SELECT 1 FROM sys.indexes
               WHERE name = N'IX_AgentStateDeadLetters_Pending' AND object_id = OBJECT_ID(N'dlq.AgentStateDeadLetters'))
    CREATE INDEX IX_AgentStateDeadLetters_Pending
        ON dlq.AgentStateDeadLetters (FailedAt)
        WHERE ReplayedAt IS NULL;
GO

-- Chapter 4: Row-Level Security on every tenant table (see scripts/008). It filters sysadmin too:
-- set SESSION_CONTEXT(N'TenantId') before reading or seeding.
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
