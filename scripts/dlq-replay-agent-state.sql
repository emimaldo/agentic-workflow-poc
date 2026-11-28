-- Replays pending dead letters of the workflow-state projection (Chapter 4, 4.4). Run it by hand once
-- the cause is fixed. Each payload goes through the same fenced upsert as SqlAgentStateStore, so an
-- old payload never overwrites a newer state; every row is marked ReplayedAt, applied or fenced out.
-- Row-Level Security: the tenant of each row is pinned in SESSION_CONTEXT before touching its state.
USE AgenticPoC;
GO

-- sqlcmd starts sessions with QUOTED_IDENTIFIER OFF; writing to a table with a filtered index needs it ON.
SET QUOTED_IDENTIFIER ON;
GO

SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;

DECLARE @DeadLetterId BIGINT, @TenantId NVARCHAR(100), @Payload NVARCHAR(MAX);
DECLARE @SessionId UNIQUEIDENTIFIER, @Stage NVARCHAR(32), @Generation INT, @OutcomeCode NVARCHAR(64),
        @ContextJson NVARCHAR(MAX), @OccurredAt DATETIMEOFFSET, @Replayed INT = 0;

DECLARE pending CURSOR LOCAL FAST_FORWARD FOR
    SELECT DeadLetterId, TenantId, Payload
    FROM dlq.AgentStateDeadLetters
    WHERE ReplayedAt IS NULL
    ORDER BY DeadLetterId;

OPEN pending;
FETCH NEXT FROM pending INTO @DeadLetterId, @TenantId, @Payload;

WHILE @@FETCH_STATUS = 0
BEGIN
    SELECT @SessionId = SessionId, @Stage = Stage, @Generation = Generation, @OutcomeCode = OutcomeCode,
           @ContextJson = ContextJson, @OccurredAt = OccurredAt
    FROM OPENJSON(@Payload) WITH (
        TenantId NVARCHAR(100) '$.TenantId',
        SessionId UNIQUEIDENTIFIER '$.SessionId',
        Stage NVARCHAR(32) '$.Stage',
        Generation INT '$.Generation',
        OutcomeCode NVARCHAR(64) '$.OutcomeCode',
        ContextJson NVARCHAR(MAX) '$.ContextJson',
        OccurredAt DATETIMEOFFSET '$.OccurredAt')
    WHERE TenantId = @TenantId; -- the payload must belong to the row's tenant

    IF @@ROWCOUNT = 1
    BEGIN
        EXEC sys.sp_set_session_context @key = N'TenantId', @value = @TenantId;

        BEGIN TRANSACTION;

        UPDATE dbo.AgentWorkflowStates WITH (UPDLOCK, HOLDLOCK)
        SET Stage = @Stage,
            Generation = @Generation,
            OutcomeCode = @OutcomeCode,
            ContextJson = COALESCE(@ContextJson, ContextJson),
            OccurredAt = @OccurredAt,
            UpdatedAt = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
        WHERE TenantId = @TenantId AND SessionId = @SessionId
          AND (Generation < @Generation OR (Generation = @Generation AND OccurredAt < @OccurredAt));

        IF @@ROWCOUNT = 0
           AND NOT EXISTS (SELECT 1 FROM dbo.AgentWorkflowStates WITH (UPDLOCK, HOLDLOCK)
                           WHERE TenantId = @TenantId AND SessionId = @SessionId)
            INSERT INTO dbo.AgentWorkflowStates
                (TenantId, SessionId, Stage, Generation, OutcomeCode, ContextJson, OccurredAt, UpdatedAt)
            VALUES
                (@TenantId, @SessionId, @Stage, @Generation, @OutcomeCode, @ContextJson, @OccurredAt,
                 TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00'));

        UPDATE dlq.AgentStateDeadLetters
        SET ReplayedAt = TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')
        WHERE DeadLetterId = @DeadLetterId;

        COMMIT TRANSACTION;
        SET @Replayed += 1;
    END;

    FETCH NEXT FROM pending INTO @DeadLetterId, @TenantId, @Payload;
END;

CLOSE pending;
DEALLOCATE pending;

-- Errata, Chapter 4: never leave a session in SERIALIZABLE or pinned to a tenant.
SET TRANSACTION ISOLATION LEVEL READ COMMITTED;
EXEC sys.sp_set_session_context @key = N'TenantId', @value = NULL;

SELECT @Replayed AS ReplayedDeadLetters;
GO
