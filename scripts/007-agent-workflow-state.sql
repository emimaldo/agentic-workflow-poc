-- 007: workflow-state projection and its dead letter queue (Chapter 4).
-- dbo.AgentWorkflowStates is written only by the drain worker, through a fenced upsert.
-- dlq.AgentStateDeadLetters keeps every payload that could not be persisted, serialized, for replay.
USE AgenticPoC;
GO

-- sqlcmd starts sessions with QUOTED_IDENTIFIER OFF; filtered indexes and RLS objects need it ON.
SET QUOTED_IDENTIFIER ON;
GO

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
