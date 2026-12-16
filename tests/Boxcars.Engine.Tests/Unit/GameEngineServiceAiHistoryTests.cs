using System.Reflection;
using System.Text.Json;
using System.Net;
using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Boxcars.Data;
using Boxcars.Engine.Domain;
using Boxcars.Engine.Tests.Fixtures;
using Boxcars.GameEngine;
using Boxcars.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Boxcars.Engine.Tests.Unit;

public class GameEngineServiceAiHistoryTests
{
    [Fact]
    public async Task EnqueueActionAsync_GameAlreadyBusy_RejectsSecondPlayerAction()
    {
        var service = CreateGameEngineServiceForTests();

        await service.EnqueueActionAsync(
            "game-1",
            new EndTurnAction
            {
                PlayerId = "Player 1",
                PlayerIndex = 0,
                ActorUserId = "player-1"
            });

        Assert.True(service.IsGameBusy("game-1"));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.EnqueueActionAsync(
                "game-1",
                new EndTurnAction
                {
                    PlayerId = "Player 1",
                    PlayerIndex = 0,
                    ActorUserId = "player-1"
                }));

        Assert.Equal("Another action is still being processed for this game. Wait for the board to finish updating and try again.", exception.Message);
    }

    [Fact]
    public async Task CreateAutomaticTurnActionAsync_AllPlayersDisconnected_ReturnsNull()
    {
        var presenceService = new GamePresenceService();
        var service = CreateGameEngineServiceForTests(presenceService);
        var (engine, _) = GameEngineFixture.CreateTestEngine();
        engine.CurrentTurn.Phase = TurnPhase.Roll;

        var gameEntity = new GameEntity
        {
            PartitionKey = "game-1",
            RowKey = "GAME",
            GameId = "game-1"
        };
        var playerStates = BotTurnServiceTestHarness.CreatePlayerStates(
            BotTurnServiceTestHarness.CreateSelections(
                BotTurnServiceTestHarness.ActivePlayerUserId,
                BotTurnServiceTestHarness.OtherPlayerUserId));

        var action = await InvokeCreateAutomaticTurnActionAsync(service, gameEntity, playerStates, engine);

        Assert.Null(action);
    }

    [Fact]
    public async Task CreateAutomaticTurnActionAsync_ConnectedPlayerPresent_ReturnsBuiltInAutomaticAction()
    {
        var presenceService = new GamePresenceService();
        presenceService.SetMockConnectionState("game-1", BotTurnServiceTestHarness.ActivePlayerUserId, isConnected: true);

        var service = CreateGameEngineServiceForTests(presenceService);
        var (engine, _) = GameEngineFixture.CreateTestEngine();
        engine.CurrentTurn.Phase = TurnPhase.Roll;

        var gameEntity = new GameEntity
        {
            PartitionKey = "game-1",
            RowKey = "GAME",
            GameId = "game-1"
        };
        var playerStates = BotTurnServiceTestHarness.CreatePlayerStates(
            BotTurnServiceTestHarness.CreateSelections(
                BotTurnServiceTestHarness.ActivePlayerUserId,
                BotTurnServiceTestHarness.OtherPlayerUserId));

        var action = await InvokeCreateAutomaticTurnActionAsync(service, gameEntity, playerStates, engine);

        Assert.IsType<RollDiceAction>(action);
    }

    [Fact]
    public async Task CreateAutomaticTurnActionAsync_ManualDrawDestinationWithWinningCash_ReturnsNullForBoardPrompt()
    {
        var presenceService = new GamePresenceService();
        presenceService.SetMockConnectionState("game-1", BotTurnServiceTestHarness.ActivePlayerUserId, isConnected: true);

        var service = CreateGameEngineServiceForTests(presenceService);
        var (engine, _) = GameEngineFixture.CreateTestEngine();
        engine.CurrentTurn.Phase = TurnPhase.DrawDestination;
        engine.CurrentTurn.ActivePlayer.Cash = engine.Settings.WinningCash;
        SetMapDefinition(service, engine.MapDefinition);

        var gameEntity = new GameEntity
        {
            PartitionKey = "game-1",
            RowKey = "GAME",
            GameId = "game-1"
        };
        var playerStates = BotTurnServiceTestHarness.CreatePlayerStates(
            BotTurnServiceTestHarness.CreateSelections(
                BotTurnServiceTestHarness.ActivePlayerUserId,
                BotTurnServiceTestHarness.OtherPlayerUserId));

        var action = await InvokeCreateAutomaticTurnActionAsync(service, gameEntity, playerStates, engine);

        Assert.Null(action);
    }

    [Fact]
    public async Task ResumeAutomaticTurnFlowAsync_LobbyGame_DoesNotCreateEngine()
    {
        var presenceService = new GamePresenceService();
        presenceService.SetMockConnectionState("game-1", "player-1", isConnected: true);

        var service = new GameEngineService(
            new TestWebHostEnvironment(),
            new ResumeAutomaticTurnFlowGamesTableClient(
                new GameEntity
                {
                    PartitionKey = "game-1",
                    RowKey = "GAME",
                    GameId = "game-1",
                    State = PersistedGameStates.Lobby
                }),
            presenceService,
            BotTurnServiceTestHarness.CreateService(presenceService),
            new GameSettingsResolver(),
            Options.Create(new BotOptions()),
            NullLogger<GameEngineService>.Instance);

        SetMapReady(service);
        SetMapDefinition(service, GameEngineFixture.CreateTestMap());

        await InvokeResumeAutomaticTurnFlowAsync(service, "game-1");

        Assert.Empty(GetCachedGameEngines(service));
    }

    [Fact]
    public async Task GetCurrentStateAsync_GameBusy_ReturnsTheStateWithoutPlayingTheTurn()
    {
        var presenceService = new GamePresenceService();
        presenceService.SetMockConnectionState("game-1", "alice-user", isConnected: true);

        var service = new GameEngineService(
            new TestWebHostEnvironment(),
            new ResumeAutomaticTurnFlowGamesTableClient(
                new GameEntity
                {
                    PartitionKey = "game-1",
                    RowKey = "GAME",
                    GameId = "game-1",
                    State = PersistedGameStates.Playing,
                    Seats =
                    [
                        new GameSeatDefinition { SeatIndex = 0, PlayerUserId = "alice-user", DisplayName = "Alice" },
                        new GameSeatDefinition { SeatIndex = 1, PlayerUserId = "bob-user", DisplayName = "Bob" }
                    ]
                }),
            presenceService,
            BotTurnServiceTestHarness.CreateService(presenceService),
            new GameSettingsResolver(),
            Options.Create(new BotOptions()),
            NullLogger<GameEngineService>.Instance);

        var (engine, _) = GameEngineFixture.CreateTestEngine();
        engine.CurrentTurn.Phase = TurnPhase.Roll;
        SetMapReady(service);
        SetMapDefinition(service, engine.MapDefinition);
        SetCachedGameEngine(service, "game-1", engine);

        // Another action holds the game.
        await service.EnqueueActionAsync("game-1", new EndTurnAction { PlayerId = "Alice", PlayerIndex = 0, ActorUserId = "alice-user" });

        // Reading the state used to roll for Alice right here, alongside whatever held the game.
        var state = await service.GetCurrentStateAsync("game-1");

        Assert.Equal(nameof(TurnPhase.Roll), state.Turn.Phase);
        Assert.Equal(TurnPhase.Roll, engine.CurrentTurn.Phase);
    }

    [Fact]
    public async Task AdvanceAutomaticTurnFlowAsync_OnlyBotsLeft_PausesAtStepLimitInsteadOfFailing()
    {
        // The only human went bankrupt and is watching, so nothing ever waits on a person.
        var presenceService = new GamePresenceService();
        presenceService.SetMockConnectionState("game-1", "alice-user", isConnected: true);

        var gameEntity = new GameEntity
        {
            PartitionKey = "game-1",
            RowKey = "GAME",
            GameId = "game-1",
            // Not Playing, so the resume the pause schedules stops straight away instead of playing on in the background.
            State = PersistedGameStates.Lobby,
            Seats =
            [
                new GameSeatDefinition { SeatIndex = 0, PlayerUserId = "alice-user", DisplayName = "Alice" },
                new GameSeatDefinition { SeatIndex = 1, PlayerUserId = "bob-bot", DisplayName = "Bob" },
                new GameSeatDefinition { SeatIndex = 2, PlayerUserId = "charlie-bot", DisplayName = "Charlie" }
            ]
        };
        var service = new GameEngineService(
            new TestWebHostEnvironment(),
            // Keeps the states the flow saves, as the real table does: the flow reads seat control back from them.
            new RecordingGamesTableClient(gameEntity),
            presenceService,
            BotTurnServiceTestHarness.CreateServiceWithUsers(
                presenceService,
                [
                    BotTurnServiceTestHarness.CreateUser("bob-bot", "Bob", isBot: true),
                    BotTurnServiceTestHarness.CreateUser("charlie-bot", "Charlie", isBot: true)
                ]),
            new GameSettingsResolver(),
            Options.Create(new BotOptions { AutomaticActionDelayMilliseconds = 0 }),
            NullLogger<GameEngineService>.Instance);

        var (engine, _) = GameEngineFixture.CreateTestEngine(GameEngineFixture.ThreePlayerNames);
        engine.Players[0].IsBankrupt = true;
        engine.Players[0].IsActive = false;
        engine.CurrentTurn.ActivePlayer = engine.Players[1];
        engine.CurrentTurn.Phase = TurnPhase.DrawDestination;
        SetMapReady(service);
        SetMapDefinition(service, engine.MapDefinition);
        SetCachedGameEngine(service, "game-1", engine);
        var startingTurnNumber = engine.CurrentTurn.TurnNumber;

        await InvokeAdvanceAutomaticTurnFlowAsync(service, gameEntity, "game-1", engine);

        Assert.True(engine.CurrentTurn.TurnNumber > startingTurnNumber);
        Assert.Equal(Boxcars.Engine.Domain.GameStatus.InProgress, engine.GameStatus);
    }

    [Fact]
    public async Task AdvanceAutomaticTurnFlowAsync_SeatPutOnAiWhileBotsPlay_KeepsTheAiControl()
    {
        // Issue #203: a player put on AI from the board while the bots were playing lost it again, because the flow
        // saved its own old copy of every seat's control with each bot action.
        var presenceService = new GamePresenceService();
        presenceService.SetMockConnectionState("game-1", "alice-user", isConnected: true);

        var gameEntity = new GameEntity
        {
            PartitionKey = "game-1",
            RowKey = "GAME",
            GameId = "game-1",
            // Not Playing, so the resume the pause schedules stops straight away instead of playing on in the background.
            State = PersistedGameStates.Lobby,
            Seats =
            [
                new GameSeatDefinition { SeatIndex = 0, PlayerUserId = "alice-user", DisplayName = "Alice" },
                new GameSeatDefinition { SeatIndex = 1, PlayerUserId = "bob-bot", DisplayName = "Bob" },
                new GameSeatDefinition { SeatIndex = 2, PlayerUserId = "charlie-bot", DisplayName = "Charlie" }
            ]
        };
        var gamesTable = new RecordingGamesTableClient(gameEntity);
        var service = new GameEngineService(
            new TestWebHostEnvironment(),
            gamesTable,
            presenceService,
            BotTurnServiceTestHarness.CreateServiceWithUsers(
                presenceService,
                [
                    BotTurnServiceTestHarness.CreateUser("bob-bot", "Bob", isBot: true),
                    BotTurnServiceTestHarness.CreateUser("charlie-bot", "Charlie", isBot: true)
                ]),
            new GameSettingsResolver(),
            Options.Create(new BotOptions { AutomaticActionDelayMilliseconds = 0 }),
            NullLogger<GameEngineService>.Instance);

        var (engine, _) = GameEngineFixture.CreateTestEngine(GameEngineFixture.ThreePlayerNames);
        engine.Players[0].IsBankrupt = true;
        engine.Players[0].IsActive = false;
        engine.CurrentTurn.ActivePlayer = engine.Players[1];
        engine.CurrentTurn.Phase = TurnPhase.DrawDestination;
        SetMapReady(service);
        SetMapDefinition(service, engine.MapDefinition);
        SetCachedGameEngine(service, "game-1", engine);

        // Right after the bots' first action is saved, the board saves Alice's seat on AI.
        gamesTable.EventAdded = botEvent =>
        {
            var snapshot = GameEventSerialization.DeserializeSnapshot(botEvent.SerializedGameState);
            snapshot.Players[0].Control.ControllerMode = SeatControllerModes.AI;
            snapshot.Players[0].Control.BotControlStatus = BotControlStatuses.Active;
            snapshot.Players[0].Control.KeepAiWhileConnected = true;
            gamesTable.Events.Add(new GameEventEntity
            {
                PartitionKey = "game-1",
                RowKey = GameEventRows.CreateRowKey(DateTime.UtcNow),
                GameId = "game-1",
                EventKind = "SeatControlUpdated",
                SerializedGameState = GameEventSerialization.SerializeSnapshot(snapshot)
            });
        };

        await InvokeAdvanceAutomaticTurnFlowAsync(service, gameEntity, "game-1", engine);

        // The bots played on after the change, and every state they saved kept Alice on AI.
        var seatControlEventIndex = gamesTable.Events.FindIndex(gameEvent => gameEvent.EventKind == "SeatControlUpdated");
        Assert.True(seatControlEventIndex >= 0 && seatControlEventIndex < gamesTable.Events.Count - 1);
        Assert.All(gamesTable.Events.Skip(seatControlEventIndex), gameEvent =>
            Assert.Equal(SeatControllerModes.AI, GameEventSerialization.DeserializeSnapshot(gameEvent.SerializedGameState).Players[0].Control.ControllerMode));
    }

    [Fact]
    public async Task CreateAutomaticTurnActionAsync_AiDrawDestinationWithinRangeAndBuffer_Declares()
    {
        var presenceService = new GamePresenceService();
        presenceService.SetMockConnectionState("game-1", BotTurnServiceTestHarness.ActivePlayerUserId, isConnected: false);
        presenceService.SetMockConnectionState("game-1", BotTurnServiceTestHarness.OtherPlayerUserId, isConnected: true);

        var service = CreateGameEngineServiceForTests(presenceService);
        var (engine, _) = GameEngineFixture.CreateTestEngine();
        engine.CurrentTurn.Phase = TurnPhase.DrawDestination;

        var activePlayer = engine.CurrentTurn.ActivePlayer;
        activePlayer.Cash = engine.Settings.WinningCash + 5_000;
        activePlayer.CurrentCity = engine.MapDefinition.Cities.First(city => string.Equals(city.Name, "Boston", StringComparison.Ordinal));
        activePlayer.CurrentNodeId = "0:1";

        var homeRailroad = engine.Railroads.First(rr => rr.Index == 0);
        homeRailroad.Owner = engine.Players[1];
        engine.Players[1].OwnedRailroads.Add(homeRailroad);

        SetMapDefinition(service, engine.MapDefinition);

        var gameEntity = new GameEntity
        {
            PartitionKey = "game-1",
            RowKey = "GAME",
            GameId = "game-1"
        };
        var playerStates = BotTurnServiceTestHarness.CreateDedicatedBotSeatPlayerStates(
            BotTurnServiceTestHarness.CreateSelections(
                BotTurnServiceTestHarness.ActivePlayerUserId,
                BotTurnServiceTestHarness.OtherPlayerUserId),
            BotTurnServiceTestHarness.ActivePlayerUserId,
            "bot-1");

        var action = await InvokeCreateAutomaticTurnActionAsync(service, gameEntity, playerStates, engine);

        Assert.IsType<DeclareAction>(action);
    }

    [Fact]
    public async Task CreateAutomaticTurnActionAsync_AiDrawDestinationAtHomeWithWinningCash_Declares()
    {
        var presenceService = new GamePresenceService();
        presenceService.SetMockConnectionState("game-1", BotTurnServiceTestHarness.ActivePlayerUserId, isConnected: false);
        presenceService.SetMockConnectionState("game-1", BotTurnServiceTestHarness.OtherPlayerUserId, isConnected: true);

        var service = CreateGameEngineServiceForTests(presenceService);
        var (engine, _) = GameEngineFixture.CreateTestEngine();
        engine.CurrentTurn.Phase = TurnPhase.DrawDestination;

        // Already home, so there is no route to plan: declaring wins on the spot.
        var activePlayer = engine.CurrentTurn.ActivePlayer;
        activePlayer.Cash = engine.Settings.WinningCash;
        Assert.Equal(activePlayer.HomeCity.Name, activePlayer.CurrentCity.Name);

        SetMapDefinition(service, engine.MapDefinition);

        var gameEntity = new GameEntity
        {
            PartitionKey = "game-1",
            RowKey = "GAME",
            GameId = "game-1"
        };
        var playerStates = BotTurnServiceTestHarness.CreateDedicatedBotSeatPlayerStates(
            BotTurnServiceTestHarness.CreateSelections(
                BotTurnServiceTestHarness.ActivePlayerUserId,
                BotTurnServiceTestHarness.OtherPlayerUserId),
            BotTurnServiceTestHarness.ActivePlayerUserId,
            "bot-1");

        var action = await InvokeCreateAutomaticTurnActionAsync(service, gameEntity, playerStates, engine);

        Assert.IsType<DeclareAction>(action);
    }

    [Fact]
    public async Task CreateAutomaticTurnActionAsync_AiDrawDestinationAtHomeWinningCashOnlyBeforeFees_PicksDestination()
    {
        var presenceService = new GamePresenceService();
        presenceService.SetMockConnectionState("game-1", BotTurnServiceTestHarness.ActivePlayerUserId, isConnected: false);
        presenceService.SetMockConnectionState("game-1", BotTurnServiceTestHarness.OtherPlayerUserId, isConnected: true);

        var service = CreateGameEngineServiceForTests(presenceService);
        var (engine, _) = GameEngineFixture.CreateTestEngine();
        engine.CurrentTurn.Phase = TurnPhase.DrawDestination;

        // Home with exactly the winning cash, but a railroad ridden earlier this turn is still owed: paying it
        // leaves the bot short, so declaring would not win.
        var activePlayer = engine.CurrentTurn.ActivePlayer;
        activePlayer.Cash = engine.Settings.WinningCash;
        Assert.Equal(activePlayer.HomeCity.Name, activePlayer.CurrentCity.Name);
        engine.CurrentTurn.RailroadsRiddenThisTurn.Add(engine.Railroads.First(railroad => railroad.Owner is null).Index);

        SetMapDefinition(service, engine.MapDefinition);

        var gameEntity = new GameEntity
        {
            PartitionKey = "game-1",
            RowKey = "GAME",
            GameId = "game-1"
        };
        var playerStates = BotTurnServiceTestHarness.CreateDedicatedBotSeatPlayerStates(
            BotTurnServiceTestHarness.CreateSelections(
                BotTurnServiceTestHarness.ActivePlayerUserId,
                BotTurnServiceTestHarness.OtherPlayerUserId),
            BotTurnServiceTestHarness.ActivePlayerUserId,
            "bot-1");

        var action = await InvokeCreateAutomaticTurnActionAsync(service, gameEntity, playerStates, engine);

        Assert.IsType<PickDestinationAction>(action);
    }

    [Fact]
    public async Task CreateAutomaticTurnActionAsync_AiDrawDestinationWithoutBuffer_PicksDestination()
    {
        var presenceService = new GamePresenceService();
        presenceService.SetMockConnectionState("game-1", BotTurnServiceTestHarness.ActivePlayerUserId, isConnected: false);
        presenceService.SetMockConnectionState("game-1", BotTurnServiceTestHarness.OtherPlayerUserId, isConnected: true);

        var service = CreateGameEngineServiceForTests(presenceService);
        var (engine, _) = GameEngineFixture.CreateTestEngine();
        engine.CurrentTurn.Phase = TurnPhase.DrawDestination;

        var activePlayer = engine.CurrentTurn.ActivePlayer;
        activePlayer.Cash = engine.Settings.WinningCash;
        activePlayer.CurrentCity = engine.MapDefinition.Cities.First(city => string.Equals(city.Name, "Boston", StringComparison.Ordinal));
        activePlayer.CurrentNodeId = "0:1";

        var homeRailroad = engine.Railroads.First(rr => rr.Index == 0);
        homeRailroad.Owner = engine.Players[1];
        engine.Players[1].OwnedRailroads.Add(homeRailroad);

        SetMapDefinition(service, engine.MapDefinition);

        var gameEntity = new GameEntity
        {
            PartitionKey = "game-1",
            RowKey = "GAME",
            GameId = "game-1"
        };
        var playerStates = BotTurnServiceTestHarness.CreateDedicatedBotSeatPlayerStates(
            BotTurnServiceTestHarness.CreateSelections(
                BotTurnServiceTestHarness.ActivePlayerUserId,
                BotTurnServiceTestHarness.OtherPlayerUserId),
            BotTurnServiceTestHarness.ActivePlayerUserId,
            "bot-1");

        var action = await InvokeCreateAutomaticTurnActionAsync(service, gameEntity, playerStates, engine);

        Assert.IsType<PickDestinationAction>(action);
    }

    [Fact]
    public void ResolveIfMatchETag_EmptyGameEntityEtag_UsesWildcard()
    {
        var gameEntity = new GameEntity
        {
            PartitionKey = "game-1",
            RowKey = "GAME",
            GameId = "game-1"
        };

        var resolved = InvokeResolveIfMatchEtag(gameEntity);

        Assert.Equal(ETag.All.ToString(), resolved.ToString());
    }

    [Fact]
    public void BuildTimelineItems_PersistedAiMoveEvent_PreservesStructuredAiAttribution()
    {
        var (engine, random) = GameEngineFixture.CreateTestEngine();
        GameEngineFixture.AdvanceToPhase(engine, random, TurnPhase.Move);

        var action = new MoveAction
        {
            PlayerId = engine.CurrentTurn.ActivePlayer.Name,
            PlayerIndex = engine.CurrentTurn.ActivePlayer.Index,
            ActorUserId = BotOptions.DefaultServerActorUserId,
            PointsTaken = ["albany", "boston"],
            SelectedSegmentKeys = ["albany|boston|0"],
            BotMetadata = new BotRecordedActionMetadata
            {
                BotDefinitionId = "bot-1",
                BotName = "El Cheapo",
                DecisionSource = "SuggestedRoute",
                FallbackReason = "OpenAI request timed out."
            }
        };

        engine.MoveAlongRoute(1);
        var snapshot = engine.ToSnapshot();
        var persistedEvent = new GameEventEntity
        {
            PartitionKey = "game-1",
            RowKey = "Event_0000000001",
            GameId = "game-1",
            EventKind = nameof(MoveAction),
            EventData = GameEventSerialization.SerializeEventData(action),
            ChangeSummary = "Alice moved to Boston.",
            SerializedGameState = JsonSerializer.Serialize(snapshot),
            OccurredUtc = DateTimeOffset.UtcNow,
            ActingPlayerIndex = 0,
            ActingUserId = BotOptions.DefaultServerActorUserId,
            CreatedBy = "Alice"
        };

        var timelineItem = Assert.Single(InvokeBuildTimelineItems(persistedEvent, null));

        Assert.Equal(EventTimelineKind.Move, timelineItem.EventKind);
        Assert.Equal("Alice moved to Boston.", timelineItem.Description);
        Assert.True(timelineItem.IsAiAction);
        Assert.Equal(BotOptions.DefaultServerActorUserId, timelineItem.ActingUserId);
        Assert.Equal("bot-1", timelineItem.BotDefinitionId);
        Assert.Equal("El Cheapo", timelineItem.BotName);
        Assert.Equal("SuggestedRoute", timelineItem.BotDecisionSource);
        Assert.Equal("OpenAI request timed out.", timelineItem.BotFallbackReason);
    }

    [Fact]
    public void BuildTimelineItems_PersistedHumanMoveEvent_DoesNotProjectAiAttribution()
    {
        var (engine, random) = GameEngineFixture.CreateTestEngine();
        GameEngineFixture.AdvanceToPhase(engine, random, TurnPhase.Move);

        var action = new MoveAction
        {
            PlayerId = engine.CurrentTurn.ActivePlayer.Name,
            PlayerIndex = engine.CurrentTurn.ActivePlayer.Index,
            ActorUserId = "alice@example.com",
            PointsTaken = ["albany", "boston"],
            SelectedSegmentKeys = ["albany|boston|0"]
        };

        engine.MoveAlongRoute(1);
        var snapshot = engine.ToSnapshot();
        var persistedEvent = new GameEventEntity
        {
            PartitionKey = "game-1",
            RowKey = "Event_0000000002",
            GameId = "game-1",
            EventKind = nameof(MoveAction),
            EventData = GameEventSerialization.SerializeEventData(action),
            ChangeSummary = "Alice moved to Boston.",
            SerializedGameState = JsonSerializer.Serialize(snapshot),
            OccurredUtc = DateTimeOffset.UtcNow,
            ActingPlayerIndex = 0,
            ActingUserId = "alice@example.com",
            CreatedBy = "Alice"
        };

        var timelineItem = Assert.Single(InvokeBuildTimelineItems(persistedEvent, null));

        Assert.False(timelineItem.IsAiAction);
        Assert.Equal("alice@example.com", timelineItem.ActingUserId);
        Assert.Equal(string.Empty, timelineItem.BotDefinitionId);
        Assert.Equal(string.Empty, timelineItem.BotName);
        Assert.Equal(string.Empty, timelineItem.BotDecisionSource);
        Assert.Equal(string.Empty, timelineItem.BotFallbackReason);
    }

    private static IReadOnlyList<EventTimelineItem> InvokeBuildTimelineItems(GameEventEntity gameEvent, GameEventEntity? previousGameEvent)
    {
        var method = typeof(GameService).GetMethod(
            "BuildTimelineItems",
            BindingFlags.NonPublic | BindingFlags.Static,
            binder: null,
            [typeof(GameEventEntity), typeof(GameEventEntity)],
            modifiers: null)
            ?? throw new InvalidOperationException("BuildTimelineItems was not found.");

        return (IReadOnlyList<EventTimelineItem>)(method.Invoke(null, [gameEvent, previousGameEvent])
            ?? throw new InvalidOperationException("BuildTimelineItems returned null."));
    }

    private static ETag InvokeResolveIfMatchEtag(GameEntity gameEntity)
    {
        var method = typeof(GameEngineService).GetMethod("ResolveIfMatchETag", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("ResolveIfMatchETag was not found.");

        return (ETag)(method.Invoke(null, [gameEntity])
            ?? throw new InvalidOperationException("ResolveIfMatchETag returned null."));
    }

    private static async Task<PlayerAction?> InvokeCreateAutomaticTurnActionAsync(
        GameEngineService service,
        GameEntity gameEntity,
        List<GamePlayerStateEntity> playerStates,
        Boxcars.Engine.Domain.GameEngine engine)
    {
        var method = typeof(GameEngineService).GetMethod("CreateAutomaticTurnActionAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("CreateAutomaticTurnActionAsync was not found.");

        var task = (Task<PlayerAction?>)(method.Invoke(service, [gameEntity, playerStates.Cast<GameSeatState>().ToList(), engine, CancellationToken.None])
            ?? throw new InvalidOperationException("CreateAutomaticTurnActionAsync returned null."));

        return await task;
    }

    private static async Task InvokeResumeAutomaticTurnFlowAsync(GameEngineService service, string gameId)
    {
        var method = typeof(GameEngineService).GetMethod("ResumeAutomaticTurnFlowAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ResumeAutomaticTurnFlowAsync was not found.");

        var task = (Task)(method.Invoke(service, [gameId])
            ?? throw new InvalidOperationException("ResumeAutomaticTurnFlowAsync returned null."));

        await task;
    }

    private static async Task InvokeAdvanceAutomaticTurnFlowAsync(
        GameEngineService service,
        GameEntity gameEntity,
        string gameId,
        Boxcars.Engine.Domain.GameEngine engine)
    {
        var method = typeof(GameEngineService).GetMethod("AdvanceAutomaticTurnFlowAsync", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("AdvanceAutomaticTurnFlowAsync was not found.");

        var task = (Task)(method.Invoke(service, [gameEntity, gameId, engine, CancellationToken.None])
            ?? throw new InvalidOperationException("AdvanceAutomaticTurnFlowAsync returned null."));

        await task;
    }

    private static IReadOnlyCollection<object> GetCachedGameEngines(GameEngineService service)
    {
        var field = typeof(GameEngineService).GetField("_gameEngines", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_gameEngines field was not found.");
        var cache = (System.Collections.IDictionary)(field.GetValue(service)
            ?? throw new InvalidOperationException("_gameEngines was null."));

        return cache.Values.Cast<object>().ToList();
    }

    private static void SetCachedGameEngine(GameEngineService service, string gameId, Boxcars.Engine.Domain.GameEngine engine)
    {
        var field = typeof(GameEngineService).GetField("_gameEngines", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_gameEngines field was not found.");
        var cache = (System.Collections.IDictionary)(field.GetValue(service)
            ?? throw new InvalidOperationException("_gameEngines was null."));

        cache[gameId] = engine;
    }

    private static GameEngineService CreateGameEngineServiceForTests()
    {
        return CreateGameEngineServiceForTests(new GamePresenceService());
    }

    private static GameEngineService CreateGameEngineServiceForTests(GamePresenceService presenceService)
    {
        return new GameEngineService(
            new TestWebHostEnvironment(),
            new TableServiceClient(new Uri("https://example.com"), new TableSharedKeyCredential("devstoreaccount1", Convert.ToBase64String(new byte[32]))),
            presenceService,
            Options.Create(new BotOptions()),
            NullLogger<GameEngineService>.Instance);
    }

    private static void SetMapReady(GameEngineService service)
    {
        var field = typeof(GameEngineService).GetField("_mapReady", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_mapReady field was not found.");
        var source = (TaskCompletionSource)(field.GetValue(service) ?? throw new InvalidOperationException("_mapReady was null."));
        source.TrySetResult();
    }

    private static void SetMapDefinition(GameEngineService service, global::Boxcars.Engine.Data.Maps.MapDefinition mapDefinition)
    {
        var field = typeof(GameEngineService).GetField("_mapDefinition", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_mapDefinition field was not found.");

        field.SetValue(service, mapDefinition);
    }

    private sealed class ResumeAutomaticTurnFlowGamesTableClient(GameEntity gameEntity) : TableClient
    {
        public override Task<Response<T>> GetEntityAsync<T>(string partitionKey, string rowKey, IEnumerable<string>? select = null, CancellationToken cancellationToken = default)
        {
            if (typeof(T) == typeof(GameEntity)
                && string.Equals(partitionKey, gameEntity.PartitionKey, StringComparison.Ordinal)
                && string.Equals(rowKey, gameEntity.RowKey, StringComparison.Ordinal))
            {
                return Task.FromResult(Response.FromValue((T)(ITableEntity)gameEntity, new FakeResponse((int)HttpStatusCode.OK)));
            }

            throw new RequestFailedException((int)HttpStatusCode.NotFound, "Not found");
        }

        public override Task<Response> AddEntityAsync<T>(T entity, CancellationToken cancellationToken = default)
        {
            return Task.FromResult<Response>(new FakeResponse((int)HttpStatusCode.NoContent));
        }

        public override AsyncPageable<T> QueryAsync<T>(string? filter = null, int? maxPerPage = null, IEnumerable<string>? select = null, CancellationToken cancellationToken = default)
        {
            return AsyncPageable<T>.FromPages([Page<T>.FromValues([], null, new FakeResponse((int)HttpStatusCode.OK))]);
        }
    }

    /// <summary>
    /// A games table that keeps the events written to it and reads them back newest first, in the order written.
    /// <see cref="EventAdded"/> runs once, after the first event is written.
    /// </summary>
    private sealed class RecordingGamesTableClient(GameEntity gameEntity) : TableClient
    {
        public List<GameEventEntity> Events { get; } = [];

        public Action<GameEventEntity>? EventAdded { get; set; }

        public override Task<Response<T>> GetEntityAsync<T>(string partitionKey, string rowKey, IEnumerable<string>? select = null, CancellationToken cancellationToken = default)
        {
            if (typeof(T) == typeof(GameEntity)
                && string.Equals(partitionKey, gameEntity.PartitionKey, StringComparison.Ordinal)
                && string.Equals(rowKey, gameEntity.RowKey, StringComparison.Ordinal))
            {
                return Task.FromResult(Response.FromValue((T)(ITableEntity)gameEntity, new FakeResponse((int)HttpStatusCode.OK)));
            }

            throw new RequestFailedException((int)HttpStatusCode.NotFound, "Not found");
        }

        public override Task<Response> AddEntityAsync<T>(T entity, CancellationToken cancellationToken = default)
        {
            if (entity is GameEventEntity gameEvent)
            {
                Events.Add(gameEvent);
                var eventAdded = EventAdded;
                EventAdded = null;
                eventAdded?.Invoke(gameEvent);
            }

            return Task.FromResult<Response>(new FakeResponse((int)HttpStatusCode.NoContent));
        }

        public override AsyncPageable<T> QueryAsync<T>(string? filter = null, int? maxPerPage = null, IEnumerable<string>? select = null, CancellationToken cancellationToken = default)
        {
            var values = typeof(T) == typeof(GameEventEntity)
                ? Events.AsEnumerable().Reverse().Cast<T>().ToList()
                : [];
            return AsyncPageable<T>.FromPages([Page<T>.FromValues(values, null, new FakeResponse((int)HttpStatusCode.OK))]);
        }
    }

    private sealed class TestWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Boxcars.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }


    private sealed class FakeResponse(int status) : Response
    {
        public override int Status => status;
        public override string ReasonPhrase => string.Empty;
        public override Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = Guid.NewGuid().ToString("N");

        public override void Dispose()
        {
        }

        protected override bool ContainsHeader(string name)
        {
            return false;
        }

        protected override IEnumerable<HttpHeader> EnumerateHeaders()
        {
            yield break;
        }

        protected override bool TryGetHeader(string name, out string value)
        {
            value = string.Empty;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, out IEnumerable<string> values)
        {
            values = [];
            return false;
        }
    }
}
