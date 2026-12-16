using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using Boxcars.Engine.Data.Maps;
using Boxcars.Engine.Events;
using Boxcars.Engine.Persistence;

namespace Boxcars.Engine.Domain;

/// <summary>
/// Root observable game engine implementing the Rail Baron game rules.
/// All action methods are synchronous, validate preconditions, and fire notifications on the same call path.
/// </summary>
public sealed class GameEngine : ObservableBase
{
    public const int AuctionBidIncrement = 500;
    public const int RoutePlanningMaximumSegments = 100;
    private const int RoutePlanningDirectnessPenaltyPerSegment = 250;
    // Each dot on an opponent's railroad weighs extra, so bots get onto friendly track as soon as they sensibly can
    // instead of riding an opponent longer just because that turn's fee is already paid.
    private const int RoutePlanningUnfriendlyPenaltyPerSegment = 500;
    private const int RoutePlanningHostileExitPenalty = 1500;
    // A route that doesn't stay on a public or grandfathered railroad the player is on and that runs to the destination
    // (see FindEstablishedRailroadsToDestination). Someone buying it while the player rides it only grandfathers them at
    // the rate they pay now; off it, a railroad bought before they get on charges its new owner's full rate.
    private const int RoutePlanningLeaveEstablishedPenalty = 2000;
    // Added to what route planning thinks a fee to the front runner costs (see FindFrontRunner), not to what's paid,
    // so routes and lay-ups pay someone else whenever that costs about the same.
    internal const int RoutePlanningFrontRunnerFeeSurcharge = 1000;
    // What a turn costs when looking for the quickest route, so fewer turns win over any fee difference.
    private const int RoutePlanningAffordableTurnWeight = 100_000;
    private static TimeSpan RoutePlanningTimeLimit { get; set; } = TimeSpan.FromSeconds(10);

    private GameStatus _gameStatus;
    private Turn _currentTurn = null!;
    private bool _allRailroadsSold;
    private Player? _winner;

    // Map infrastructure
    private IRandomProvider _randomProvider = null!;
    private Dictionary<string, TrainDot> _dotLookup = null!;
    private Dictionary<string, List<RouteGraphEdge>> _adjacency = null!;
    private Dictionary<string, CityDefinition> _cityByNodeId = null!;
    private Dictionary<string, CityDefinition> _cityByName = null!;
    private GameSettings _settings = null!;
    private Dictionary<int, Railroad>? _railroadsByIndex;
    private IReadOnlyList<RoutePlanningCityCoverageEntry>? _routePlanningCityCoverage;

    // Railroad purchase prices (based on official Rail Baron rules)
    private static readonly int[] RailroadPrices = new int[]
    {
        // Prices indexed by railroad index (0-based)
        // These are approximate standard Rail Baron prices
        4000, 4000, 8000, 8000, 10000, 10000, 12000, 12000,
        14000, 14000, 16000, 16000, 18000, 18000, 20000, 20000,
        22000, 22000, 24000, 24000, 25000, 25000, 30000, 30000,
        35000, 35000, 40000, 40000
    };

    // Public railroad indices (railroads that cannot be purchased)
    // Typically none in standard Rail Baron, but configurable
    private static readonly HashSet<int> PublicRailroadIndices = new();

    #region Observable Properties

    /// <summary>Overall game state.</summary>
    public GameStatus GameStatus
    {
        get => _gameStatus;
        private set => SetField(ref _gameStatus, value);
    }

    /// <summary>All players in turn order.</summary>
    public ObservableCollection<Player> Players { get; } = new();

    /// <summary>All railroads from map definition.</summary>
    public ObservableCollection<Railroad> Railroads { get; } = new();

    /// <summary>Current turn state.</summary>
    public Turn CurrentTurn
    {
        get => _currentTurn;
        private set => SetField(ref _currentTurn, value);
    }

    /// <summary>True when all non-public railroads are owned.</summary>
    public bool AllRailroadsSold
    {
        get => _allRailroadsSold;
        private set => SetField(ref _allRailroadsSold, value);
    }

    /// <summary>Set when game ends.</summary>
    public Player? Winner
    {
        get => _winner;
        private set => SetField(ref _winner, value);
    }

    /// <summary>Reference to the loaded map definition.</summary>
    public MapDefinition MapDefinition { get; private set; } = null!;

    /// <summary>
    /// The go-in-or-lay-up comparison from the last route suggested for the active player's move; null when the last
    /// suggestion wasn't for a move.
    /// </summary>
    public DestinationApproachDecision? LastApproachDecision { get; private set; }

    /// <summary>The Stats tab's running totals.</summary>
    public GameStatistics Statistics { get; private set; } = new();

    // The active player's route for this move: planned once, right after the roll when the game is saved (see
    // ToSnapshot), and saved with it, so the board, automove and bots all use it instead of planning again.
    private PlannedMove? _plannedMove;

    private sealed record PlannedMove(string Key, Route Route, DestinationApproachDecision? Approach);

    public GameSettings Settings => _settings;

    private IReadOnlyDictionary<int, Railroad> RailroadsByIndex => _railroadsByIndex ??= Railroads.ToDictionary(railroad => railroad.Index);

    internal IReadOnlyList<RoutePlanningCityCoverageEntry> RoutePlanningCityCoverage => _routePlanningCityCoverage ??= BuildRoutePlanningCityCoverage();

    #endregion

    #region Domain Events

    public event EventHandler<DestinationAssignedEventArgs>? DestinationAssigned;
    public event EventHandler<DestinationReachedEventArgs>? DestinationReached;
    public event EventHandler<UsageFeeChargedEventArgs>? UsageFeeCharged;
    public event EventHandler<AuctionStartedEventArgs>? AuctionStarted;
    public event EventHandler<AuctionCompletedEventArgs>? AuctionCompleted;
    public event EventHandler<TurnStartedEventArgs>? TurnStarted;
    public event EventHandler<GameOverEventArgs>? GameOver;
    public event EventHandler<PlayerBankruptEventArgs>? PlayerBankrupt;
    public event EventHandler<LocomotiveUpgradedEventArgs>? LocomotiveUpgraded;

    #endregion

    #region Construction

    /// <summary>
    /// Creates a new game with the given map, players, and random provider.
    /// </summary>
    public GameEngine(MapDefinition mapDefinition, IReadOnlyList<string> playerNames, IRandomProvider randomProvider, int superchiefPrice = 40_000)
        : this(mapDefinition, playerNames, randomProvider, GameSettings.Default with { SuperchiefPrice = superchiefPrice })
    {
    }

    public GameEngine(MapDefinition mapDefinition, IReadOnlyList<string> playerNames, IRandomProvider randomProvider, GameSettings settings)
    {
        ArgumentNullException.ThrowIfNull(mapDefinition);
        ArgumentNullException.ThrowIfNull(playerNames);
        ArgumentNullException.ThrowIfNull(randomProvider);
        ArgumentNullException.ThrowIfNull(settings);

        Initialize(mapDefinition, playerNames, randomProvider, settings);
    }

    private void Initialize(MapDefinition mapDefinition, IReadOnlyList<string> playerNames, IRandomProvider randomProvider, GameSettings settings)
    {
        var normalizedSettings = settings;

        if (playerNames.Count < 2)
            throw new ArgumentException("At least 2 players are required.", nameof(playerNames));
        if (playerNames.Count > 6)
            throw new ArgumentException("At most 6 players are allowed.", nameof(playerNames));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < playerNames.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(playerNames[i]))
                throw new ArgumentException($"Player name at index {i} is null or empty.", nameof(playerNames));
            if (!seen.Add(playerNames[i]))
                throw new ArgumentException($"Duplicate player name: '{playerNames[i]}'.", nameof(playerNames));
        }

        MapDefinition = mapDefinition;
        _randomProvider = randomProvider;
        _settings = normalizedSettings;

        // Build map graph
        _dotLookup = mapDefinition.TrainDots.ToDictionary(
            d => NodeKey(d.RegionIndex, d.DotIndex),
            d => d,
            StringComparer.OrdinalIgnoreCase);

        _adjacency = BuildAdjacency(mapDefinition);

        _cityByNodeId = new Dictionary<string, CityDefinition>(StringComparer.OrdinalIgnoreCase);
        _cityByName = new Dictionary<string, CityDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var city in mapDefinition.Cities)
        {
            if (city.MapDotIndex.HasValue)
            {
                var region = mapDefinition.Regions.FirstOrDefault(r => r.Code == city.RegionCode);
                if (region != null)
                {
                    var nodeId = NodeKey(region.Index, city.MapDotIndex.Value);
                    _cityByNodeId[nodeId] = city;
                }
            }
            _cityByName[city.Name] = city;
        }

        // Initialize railroads
        foreach (var rd in mapDefinition.Railroads)
        {
            int price = rd.PurchasePrice ?? GetRailroadPurchasePrice(rd.Index);
            bool isPublic = PublicRailroadIndices.Contains(rd.Index);
            Railroads.Add(new Railroad(rd, price, isPublic));
        }

        // Initialize players with random home cities
        for (int i = 0; i < playerNames.Count; i++)
        {
            var player = new Player(playerNames[i], i, _settings);
            var homeCity = DrawRandomCity();
            player.HomeCity = homeCity;
            player.CurrentCity = homeCity;

            // Set the player's current node ID based on home city
            if (homeCity.MapDotIndex.HasValue)
            {
                var region = mapDefinition.Regions.FirstOrDefault(r => r.Code == homeCity.RegionCode);
                if (region != null)
                {
                    player.CurrentNodeId = NodeKey(region.Index, homeCity.MapDotIndex.Value);
                }
            }

            Players.Add(player);
        }

        // Initialize turn
        _currentTurn = new Turn
        {
            ActivePlayer = Players[0],
            TurnNumber = 1
        };

        PrepareTurnForActivePlayer(Players[0]);

        GameStatus = GameStatus.InProgress;
    }

    private GameEngine(MapDefinition mapDefinition, IRandomProvider randomProvider, GameSettings settings)
    {
        MapDefinition = mapDefinition;
        _randomProvider = randomProvider;
        _settings = settings;

        _dotLookup = mapDefinition.TrainDots.ToDictionary(
            d => NodeKey(d.RegionIndex, d.DotIndex),
            d => d,
            StringComparer.OrdinalIgnoreCase);

        _adjacency = BuildAdjacency(mapDefinition);

        _cityByNodeId = new Dictionary<string, CityDefinition>(StringComparer.OrdinalIgnoreCase);
        _cityByName = new Dictionary<string, CityDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var city in mapDefinition.Cities)
        {
            if (city.MapDotIndex.HasValue)
            {
                var region = mapDefinition.Regions.FirstOrDefault(r => r.Code == city.RegionCode);
                if (region != null)
                {
                    _cityByNodeId[NodeKey(region.Index, city.MapDotIndex.Value)] = city;
                }
            }
            _cityByName[city.Name] = city;
        }
    }

    /// <summary>
    /// Private constructor for snapshot restoration.
    /// </summary>
    private GameEngine(MapDefinition mapDefinition, IRandomProvider randomProvider, int superchiefPrice)
        : this(mapDefinition, randomProvider, GameSettings.Default with { SuperchiefPrice = superchiefPrice })
    {
    }

    #endregion

    #region Action Methods

    /// <summary>
    /// Draws a destination for the active player using region/city lookup tables.
    /// </summary>
    public CityDefinition DrawDestination()
    {
        EnsureInProgress();
        var player = CurrentTurn.ActivePlayer;

        if (CurrentTurn.Phase != TurnPhase.DrawDestination)
            throw new InvalidOperationException("Not in DrawDestination phase.");
        if (player.Destination != null)
            throw new InvalidOperationException("Player already has a destination.");

        var city = DrawRandomCity();
        if (string.Equals(city.RegionCode, player.CurrentCity.RegionCode, StringComparison.OrdinalIgnoreCase))
        {
            var pendingRegionChoice = BuildPendingRegionChoice(player, city.RegionCode, PendingDestinationAssignmentKind.NormalDestination);
            if (pendingRegionChoice is not null)
            {
                CurrentTurn.PendingRegionChoice = pendingRegionChoice;
                CurrentTurn.Phase = TurnPhase.RegionChoice;
                return city;
            }
        }

        FinalizeDestinationAssignment(player, city, PendingDestinationAssignmentKind.NormalDestination);
        return city;
    }

    public CityDefinition ChooseHomeCity(string cityName)
    {
        EnsureInProgress();

        if (CurrentTurn.Phase != TurnPhase.HomeCityChoice)
            throw new InvalidOperationException("Not in HomeCityChoice phase.");

        ArgumentException.ThrowIfNullOrWhiteSpace(cityName);

        var player = CurrentTurn.ActivePlayer;
        var pendingHomeCityChoice = CurrentTurn.PendingHomeCityChoice
            ?? throw new InvalidOperationException("No pending home-city choice exists.");

        if (!pendingHomeCityChoice.EligibleCityNames.Contains(cityName, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"City '{cityName}' is not an eligible home-city choice.");

        var city = MapDefinition.Cities.FirstOrDefault(candidate =>
            string.Equals(candidate.Name, cityName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(candidate.RegionCode, pendingHomeCityChoice.RegionCode, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Home city '{cityName}' was not found in region '{pendingHomeCityChoice.RegionCode}'.");

        SetPlayerHomeCity(player, city);
        player.HasResolvedHomeCityChoice = true;
        CurrentTurn.PendingHomeCityChoice = null;
        CurrentTurn.Phase = player.Destination is not null
            ? TurnPhase.Roll
            : TurnPhase.DrawDestination;

        return city;
    }

    public void ResolveHomeSwap(bool swapHomeAndDestination)
    {
        EnsureInProgress();

        if (CurrentTurn.Phase != TurnPhase.HomeSwap)
            throw new InvalidOperationException("Not in HomeSwap phase.");

        var player = CurrentTurn.ActivePlayer;
        _ = CurrentTurn.PendingHomeSwap
            ?? throw new InvalidOperationException("No pending home swap exists.");

        if (swapHomeAndDestination)
        {
            var originalHome = player.HomeCity;
            var firstDestination = player.Destination
                ?? throw new InvalidOperationException("A destination is required to perform a home swap.");

            SetPlayerHomeCity(player, firstDestination);
            player.Destination = originalHome;
            player.TripOriginCity = player.HomeCity;
            player.ActiveRoute = null;
            player.RouteProgressIndex = 0;
        }

        player.HasResolvedHomeSwap = true;
        CurrentTurn.PendingHomeSwap = null;
        CurrentTurn.Phase = HasPreparedBonusMove()
            ? TurnPhase.Move
            : TurnPhase.Roll;
    }

    public void Declare()
    {
        EnsureInProgress();

        var player = CurrentTurn.ActivePlayer;
        if (CurrentTurn.Phase != TurnPhase.DrawDestination)
            throw new InvalidOperationException("Not in DrawDestination phase.");
        if (player.Destination != null)
            throw new InvalidOperationException("Player already has a destination.");
        if (player.Cash < _settings.WinningCash)
            throw new InvalidOperationException("Player does not have enough cash to declare.");

        // Declaring at home wins outright, once this turn's fees are paid. If the fees leave the player short they
        // declare as usual, and the end-of-turn fee check withdraws the declaration.
        if (string.Equals(player.CurrentCity.Name, player.HomeCity.Name, StringComparison.OrdinalIgnoreCase)
            && TryWinAtHomeAfterFees(player))
        {
            return;
        }

        player.HasDeclared = true;
        player.TripOriginCity = player.CurrentCity;
        player.ActiveRoute = null;
        player.RouteProgressIndex = 0;

        var city = DrawRandomCity();
        if (string.Equals(city.RegionCode, player.CurrentCity.RegionCode, StringComparison.OrdinalIgnoreCase))
        {
            var pendingRegionChoice = BuildPendingRegionChoice(player, city.RegionCode, PendingDestinationAssignmentKind.DeclaredAlternateDestination);
            if (pendingRegionChoice is not null)
            {
                CurrentTurn.PendingRegionChoice = pendingRegionChoice;
                CurrentTurn.Phase = TurnPhase.RegionChoice;
                return;
            }
        }

        FinalizeDestinationAssignment(player, city, PendingDestinationAssignmentKind.DeclaredAlternateDestination);
    }

    public CityDefinition ChooseDestinationRegion(string regionCode)
    {
        EnsureInProgress();

        if (CurrentTurn.Phase != TurnPhase.RegionChoice)
        {
            throw new InvalidOperationException("Not in RegionChoice phase.");
        }

        var player = CurrentTurn.ActivePlayer;
        var pendingRegionChoice = CurrentTurn.PendingRegionChoice
            ?? throw new InvalidOperationException("No pending region choice exists.");

        if (!pendingRegionChoice.EligibleRegionCodes.Contains(regionCode, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Region '{regionCode}' is not an eligible replacement region.");
        }

        var city = DrawRandomCityFromRegion(regionCode);
        var assignmentKind = pendingRegionChoice.AssignmentKind;
        CurrentTurn.PendingRegionChoice = null;
        FinalizeDestinationAssignment(player, city, assignmentKind);
        return city;
    }

    /// <summary>
    /// Rolls dice for the active player based on their locomotive type.
    /// </summary>
    public DiceResult RollDice()
    {
        EnsureInProgress();

        if (CurrentTurn.Phase != TurnPhase.Roll)
            throw new InvalidOperationException("Not in Roll phase.");

        var player = CurrentTurn.ActivePlayer;
        DiceResult result;

        if (player.LocomotiveType == LocomotiveType.Superchief)
        {
            // 3d6 — white dice + red die rolled together
            var dice = _randomProvider.RollDiceIndividual(3);
            result = new DiceResult(new[] { dice[0], dice[1] }, dice[2]);
        }
        else
        {
            // 2d6
            var dice = _randomProvider.RollDiceIndividual(2);
            result = new DiceResult(dice);
        }

        CurrentTurn.DiceResult = result;
        CurrentTurn.MovementAllowance = result.Total;
        CurrentTurn.MovementRemaining = result.Total;
        CurrentTurn.ArrivalResolution = null;

        // Check bonus roll eligibility
        bool bonusAvailable = false;
        if (player.LocomotiveType == LocomotiveType.Freight && result.IsDoubles && result.WhiteDice[0] == 6)
        {
            bonusAvailable = true;
        }
        else if (player.LocomotiveType == LocomotiveType.Express && result.IsDoubles)
        {
            bonusAvailable = true;
        }
        // Superchief: no separate bonus (red die already included)

        CurrentTurn.BonusRollAvailable = bonusAvailable;

        // Advance to Move phase
        CurrentTurn.Phase = TurnPhase.Move;

        return result;
    }

    /// <summary>
    /// Moves the active player along their route by the given number of steps.
    /// </summary>
    public void MoveAlongRoute(int steps)
    {
        EnsureInProgress();

        if (CurrentTurn.Phase != TurnPhase.Move)
            throw new InvalidOperationException("Not in Move phase.");
        if (steps <= 0)
            throw new ArgumentException("Steps must be positive.", nameof(steps));
        if (steps > CurrentTurn.MovementRemaining)
            throw new InvalidOperationException("Exceeds movement remaining.");

        var player = CurrentTurn.ActivePlayer;
        if (player.ActiveRoute == null)
            throw new InvalidOperationException("No active route set.");

        var route = player.ActiveRoute;
        int currentIndex = player.RouteProgressIndex;
        var traversedNodeIds = new List<string>();

        // Validate we have enough nodes to move
        int targetIndex = currentIndex + steps;
        if (targetIndex >= route.NodeIds.Count)
            targetIndex = route.NodeIds.Count - 1;

        int actualSteps = targetIndex - currentIndex;

        // Track segments and validate non-reuse
        for (int i = currentIndex; i < targetIndex; i++)
        {
            if (i >= route.Segments.Count) break;
            var segment = route.Segments[i];
            var track = TrackOf(segment.FromNodeId, segment.ToNodeId, segment.RailroadIndex);

            if (track.Any(player.UsedSegments.Contains))
            {
                // Stop movement before the duplicate — the route planner should
                // have avoided this, but treat it as the end of valid movement.
                targetIndex = i;
                break;
            }

            player.UsedSegments.UnionWith(track);
            CurrentTurn.RailroadsRiddenThisTurn.Add(segment.RailroadIndex);
            TrackRailroadFeeRate(player, segment.RailroadIndex);
            UpdateGrandfatheredRailroadAccess(player, segment.RailroadIndex);
            traversedNodeIds.Add(route.NodeIds[i + 1]);
        }

        // Update position
        player.RouteProgressIndex = targetIndex;
        string newNodeId = route.NodeIds[targetIndex];
        player.CurrentNodeId = newNodeId;

        // Update CurrentCity if the new node is a city
        if (_cityByNodeId.TryGetValue(newNodeId, out var city))
        {
            player.CurrentCity = city;
        }

        // Recalculate in case targetIndex was reduced by segment-reuse safety net
        actualSteps = targetIndex - currentIndex;
        CurrentTurn.MovementRemaining -= actualSteps;
    TryResolveRovers(player, traversedNodeIds);

        // Check if arrived at destination.
        // Use the destination's canonical node id first, then fall back to city-name resolution.
        var destinationNodeId = player.Destination is null ? null : FindCityNodeId(player.Destination);
        var arrivedAtDestination = player.Destination != null &&
            (
                (!string.IsNullOrWhiteSpace(destinationNodeId)
                    && string.Equals(newNodeId, destinationNodeId, StringComparison.OrdinalIgnoreCase))
                || (_cityByNodeId.TryGetValue(newNodeId, out var arrivalCity)
                    && string.Equals(arrivalCity.Name, player.Destination.Name, StringComparison.OrdinalIgnoreCase))
                || string.Equals(player.CurrentCity.Name, player.Destination.Name, StringComparison.OrdinalIgnoreCase)
            );

        if (!arrivedAtDestination)
        {
            player.DistanceToDestination = ShortestDistanceToDestination(player);
            player.DistancePlannedTo = player.Destination?.Name;
        }

        if (arrivedAtDestination)
        {
            // The next trip finds its own distance, even to the same city.
            player.DistanceToDestination = 0;
            player.DistancePlannedTo = null;
            if (!string.Equals(player.CurrentCity.Name, player.Destination!.Name, StringComparison.OrdinalIgnoreCase))
            {
                player.CurrentCity = player.Destination;
            }

            HandleArrival(player, actualSteps);
        }
        else if (CurrentTurn.MovementRemaining <= 0)
        {
            // No more movement — check for bonus roll
            if (CurrentTurn.BonusRollAvailable)
            {
                StartBonusMove(player);
            }
            else
            {
                // Movement complete without arrival: resolve fees immediately and finish the turn flow.
                CurrentTurn.Phase = TurnPhase.UseFees;
                ResolveUseFees();
            }
        }
    }

    /// <summary>
    /// Computes cheapest route from player's current position to destination.
    /// Does NOT mutate state.
    /// </summary>
    public Route SuggestRoute()
    {
        return SuggestRouteForPlayer(CurrentTurn.ActivePlayer.Index);
    }

    /// <summary>
    /// Computes the cheapest route for the specified player from their current position to their destination.
    /// Does NOT mutate state.
    /// </summary>
    public Route SuggestRouteForPlayer(int playerIndex)
    {
        return SuggestRouteForPlayer(playerIndex, new RouteSuggestionOptions());
    }

    /// <summary>
    /// The player's distance to their destination for saving (see <see cref="Player.DistanceToDestination"/>): found
    /// once for a new destination, then kept until their move is planned or they move. 0 with no destination.
    /// </summary>
    private int? GetDistanceToDestination(Player player)
    {
        if (player.Destination is null || string.IsNullOrWhiteSpace(player.CurrentNodeId))
        {
            return 0;
        }

        if (string.Equals(player.DistancePlannedTo, player.Destination.Name, StringComparison.OrdinalIgnoreCase))
        {
            return player.DistanceToDestination;
        }

        player.DistanceToDestination = ShortestDistanceToDestination(player);
        player.DistancePlannedTo = player.Destination.Name;
        return player.DistanceToDestination;
    }

    /// <summary>The fewest dots to the player's destination on track not yet ridden this trip, whatever it costs; null when there's no way.</summary>
    private int? ShortestDistanceToDestination(Player player)
    {
        return player.CurrentNodeId is { } startNodeId
            && player.Destination is { } destination
            && FindCityNodeId(destination) is { } destNodeId
            && FindShortestRoute(startNodeId, destNodeId, player) is { } route
                ? route.Segments.Count
                : null;
    }

    /// <summary>
    /// Computes the cheapest route for the specified player from their current position: to an opponent who has
    /// declared, to rover them, otherwise to the player's destination (or <see cref="RouteSuggestionOptions.DestinationNodeId"/>).
    /// The one route planner, for bots and for the routes suggested to people. Does NOT mutate state.
    /// </summary>
    public Route SuggestRouteForPlayer(int playerIndex, RouteSuggestionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (playerIndex < 0 || playerIndex >= Players.Count)
            throw new ArgumentOutOfRangeException(nameof(playerIndex));

        var player = Players[playerIndex];
        var isThisMove = options.DestinationNodeId is null && options.PlayersNotToRover.Count == 0 && IsThisTurnsMovementKnown(player);
        if (!isThisMove)
        {
            return PlanRouteForPlayer(player, options);
        }

        var key = PlannedMoveKey(player);
        if (_plannedMove is { } planned && planned.Key == key)
        {
            LastApproachDecision = planned.Approach;
            return planned.Route;
        }

        var route = PlanRouteForPlayer(player, options);
        _plannedMove = new PlannedMove(key, route, LastApproachDecision);
        player.DistanceToDestination = route.Segments.Count;
        player.DistancePlannedTo = player.Destination?.Name;
        return route;
    }

    /// <summary>
    /// The ways to make the active player's move this roll, for the player to choose, in this order: the lay-up the
    /// go-in-or-lay-up comparison found (<see cref="AlternativeRouteKind.StayFriendly"/>),
    /// <see cref="AlternativeRouteKind.Direct"/>, and for each opponent with railroads, the cheapest route riding only
    /// theirs (<see cref="AlternativeRouteKind.ViaPlayer"/>). Offered only when the destination is unfriendly or the
    /// player starts where only opponents' railroads run (so which one to leave on is the choice), and the cheapest
    /// route's move this roll rides an opponent's railroad. The first making the same move this roll as
    /// <paramref name="recommended"/> (the route <see cref="SuggestRouteForPlayer(int, RouteSuggestionOptions)"/> just
    /// gave them) is marked <see cref="AlternativeRoute.IsRecommended"/>. Routes making the same move are all offered.
    /// Does NOT mutate state.
    /// </summary>
    public IReadOnlyList<AlternativeRoute> SuggestAlternativeRoutes(int playerIndex, Route recommended)
    {
        ArgumentNullException.ThrowIfNull(recommended);
        if (playerIndex < 0 || playerIndex >= Players.Count)
            throw new ArgumentOutOfRangeException(nameof(playerIndex));

        var player = Players[playerIndex];
        if (!IsThisTurnsMovementKnown(player)
            || recommended.Segments.Count == 0
            || player.CurrentNodeId is not { } startNodeId
            || player.Destination is not { } destination
            || FindCityNodeId(destination) is not { } destNodeId
            || (IsFriendlyCityNodeForPlayer(player, destNodeId) && IsFriendlyCityNodeForPlayer(player, startNodeId)))
        {
            return [];
        }

        var movement = CurrentTurn.MovementRemaining;
        if (FindCheapestRoute(startNodeId, destNodeId, player) is not { } cheapest
            || !cheapest.Segments.Take(movement).Any(segment => IsUnfriendlyRailroadForPlayer(player, segment.RailroadIndex)))
        {
            return [];
        }

        // What the player commits is this roll's move, so routes that make the same move are the same choice.
        string MoveKey(Route route) => string.Join(';', route.Segments.Take(movement).Select(segment => $"{segment.FromNodeId}|{segment.ToNodeId}|{segment.RailroadIndex}"));
        var recommendedMove = MoveKey(recommended);
        var alternatives = new List<AlternativeRoute>();
        void Offer(AlternativeRouteKind kind, Route? route, Player? viaPlayer = null)
        {
            if (route is not { Segments.Count: > 0 })
            {
                return;
            }

            // Routes making the same move are all offered: each says something different about the way ahead. The first
            // making the recommended move stands for the recommendation and is it, so the player gets exactly it.
            var isRecommended = !alternatives.Any(alternative => alternative.IsRecommended)
                && string.Equals(MoveKey(route), recommendedMove, StringComparison.OrdinalIgnoreCase);
            alternatives.Add(new AlternativeRoute(kind, isRecommended ? recommended : route, viaPlayer, isRecommended));
        }

        // The comparison runs with the recommended route, so its best lay-up is there even when going in won.
        if (LastApproachDecision is { Evaluated: true, LayUpSteps.Count: > 0 } approach)
        {
            Offer(AlternativeRouteKind.StayFriendly, BuildLayUpRoute(player, startNodeId, approach));
        }

        Offer(AlternativeRouteKind.Direct, FindDirectRoute(startNodeId, destNodeId, player));

        foreach (var opponent in Players.Where(opponent => opponent != player && !opponent.IsBankrupt && Railroads.Any(railroad => railroad.Owner == opponent)))
        {
            var viaOpponent = FindCheapestRoute(
                startNodeId,
                destNodeId,
                player,
                canRide: railroad => railroad.Owner == opponent || !IsUnfriendlyRailroadForPlayer(player, railroad.Index));
            if (viaOpponent is not null && viaOpponent.Segments.Any(segment => RailroadsByIndex.TryGetValue(segment.RailroadIndex, out var railroad) && railroad.Owner == opponent))
            {
                Offer(AlternativeRouteKind.ViaPlayer, viaOpponent, opponent);
            }
        }

        return alternatives;
    }

    /// <summary>
    /// Whether one of the railroads at the node is the player's own, unowned, or one they're grandfathered on: a city
    /// the player can reach or leave without paying an opponent, or a dot on such track.
    /// </summary>
    private bool IsFriendlyCityNodeForPlayer(Player player, string nodeId)
    {
        return _adjacency.TryGetValue(nodeId, out var edges)
            && edges.Any(edge => !IsUnfriendlyRailroadForPlayer(player, edge.RailroadIndex));
    }

    /// <summary>
    /// What the active player's move is planned from: the turn, where they are, the movement left, and the trip.
    /// Nothing else the planner reads changes while they move.
    /// </summary>
    private string PlannedMoveKey(Player player)
    {
        return $"{CurrentTurn.TurnNumber}|{player.Index}|{player.CurrentNodeId}|{CurrentTurn.MovementRemaining}|{player.Destination?.Name}|{player.UsedSegments.Count}";
    }

    private Route PlanRouteForPlayer(Player player, RouteSuggestionOptions options)
    {
        string? startNodeId = player.CurrentNodeId;
        if (startNodeId == null)
            throw new InvalidOperationException("Player has no current node position.");

        if (options.DestinationNodeId is { } destinationOverride)
        {
            if (player == CurrentTurn.ActivePlayer)
            {
                LastApproachDecision = null;
            }

            return FindCheapestRoute(startNodeId, destinationOverride, player)!;
        }

        if (player.Destination == null)
            throw new InvalidOperationException("No destination assigned.");

        // Find destination node ID
        string? destNodeId = FindCityNodeId(player.Destination);
        if (destNodeId == null)
            throw new InvalidOperationException($"Cannot find node for destination city '{player.Destination.Name}'.");

        if (PlanRoverChase(player, startNodeId, destNodeId, options) is { } roverRoute)
        {
            if (player == CurrentTurn.ActivePlayer)
            {
                LastApproachDecision = null;
            }

            return roverRoute;
        }

        // Use Dijkstra to find cheapest route considering use fees
        var route = FindCheapestRoute(startNodeId, destNodeId, player)!;

        // A declared player who can get home this turn with the winning cash left after fees goes and wins.
        if (FindWinningRoute(player, startNodeId, destNodeId, route) is { } winningRoute)
        {
            if (player == CurrentTurn.ActivePlayer)
            {
                LastApproachDecision = new DestinationApproachDecision { Evaluated = true, Reason = "Going in wins the game" };
            }

            return winningRoute;
        }

        route = FindAffordableRoute(player, startNodeId, destNodeId, route) ?? route;
        return ApplyDestinationApproach(player, startNodeId, destNodeId, route);
    }

    /// <summary>
    /// With this turn's roll known, when the cheapest route's fees this turn are more than the player can pay (so they'd
    /// sell a railroad): the quickest route instead, when it leaves less unpaid. A quickest route that arrives this turn
    /// collects the payout before the fees are paid, so it often pays for itself. Null when the cheapest route is fine.
    /// </summary>
    private Route? FindAffordableRoute(Player player, string startNodeId, string destNodeId, Route cheapest)
    {
        if (!IsThisTurnsMovementKnown(player))
        {
            return null;
        }

        // A declared player's trip home may pay nothing.
        var payout = player.HasDeclared && string.Equals(player.Destination?.Name, player.HomeCity.Name, StringComparison.OrdinalIgnoreCase)
            ? 0
            : GetTripPayout(player);

        int Shortfall(Route route)
        {
            var thisTurn = route.Segments.Take(CurrentTurn.MovementRemaining).ToList();
            var fees = CalculateFeeAmount(player, CurrentTurn.RailroadsRiddenThisTurn.Concat(thisTurn.Select(segment => segment.RailroadIndex)));
            var arrives = route.Segments.Count > 0
                && route.Segments.Count <= CurrentTurn.MovementRemaining
                && string.Equals(route.NodeIds[^1], destNodeId, StringComparison.OrdinalIgnoreCase);
            return Math.Max(0, fees - player.Cash - (arrives ? payout : 0));
        }

        var cheapestShortfall = Shortfall(cheapest);
        if (cheapestShortfall == 0)
        {
            return null;
        }

        var quickest = FindCheapestRoute(startNodeId, destNodeId, player, extraTurnWeight: RoutePlanningAffordableTurnWeight);
        return quickest is not null && Shortfall(quickest) < cheapestShortfall ? quickest : null;
    }

    /// <summary>
    /// For a declared player headed home with this turn's roll known: a route that gets home this turn with the
    /// winning cash left after this turn's fees (see <see cref="TryWinAtHomeAfterFees"/>), or null when none does. The
    /// cheapest route is used when it wins; otherwise the quickest, which may pay more but still win.
    /// </summary>
    private Route? FindWinningRoute(Player player, string startNodeId, string destNodeId, Route cheapest)
    {
        if (!player.HasDeclared
            || !IsThisTurnsMovementKnown(player)
            || !string.Equals(player.Destination?.Name, player.HomeCity.Name, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var feesAlreadyOwed = CalculatePendingFeeAmount(player);
        bool WinsThisTurn(Route? candidate) => candidate is not null
            && candidate.Segments.Count > 0
            && candidate.Segments.Count <= CurrentTurn.MovementRemaining
            && string.Equals(candidate.NodeIds[^1], destNodeId, StringComparison.OrdinalIgnoreCase)
            && player.Cash - feesAlreadyOwed - candidate.TotalCost >= _settings.WinningCash;

        if (WinsThisTurn(cheapest))
        {
            return cheapest;
        }

        var quickest = FindCheapestRoute(startNodeId, destNodeId, player, extraTurnWeight: _settings.WinningCash);
        return WinsThisTurn(quickest) ? quickest : null;
    }

    /// <summary>
    /// A route that rovers every declared opponent the player can reach, or null when there are none. Landing on or
    /// passing through a declared player rovers them (see <see cref="TryResolveRovers"/>), so the route catches the one
    /// it gets to soonest (then the cheaper way), goes on from there to the next, and once they're all caught carries on
    /// to the destination, so movement left after a catch isn't wasted. Catching a declared player is worth the rover
    /// cash, and each turn spent getting there gives them a turn to move on: a leg that catches them sooner wins unless
    /// it costs more than the rover pays.
    /// </summary>
    private Route? PlanRoverChase(Player player, string startNodeId, string destNodeId, RouteSuggestionOptions options)
    {
        // Out of reach on unused track (e.g. on a dot already ridden this trip), a declared player isn't chased.
        var remaining = Players.Where(candidate => candidate != player
                && candidate.HasDeclared
                && !options.PlayersNotToRover.Contains(candidate.Index)
                && !string.IsNullOrWhiteSpace(candidate.CurrentNodeId)
                && !string.Equals(candidate.CurrentNodeId, startNodeId, StringComparison.OrdinalIgnoreCase)
                && IsReachableOnUnusedTrack(player, startNodeId, candidate.CurrentNodeId))
            .ToList();
        if (remaining.Count == 0)
        {
            return null;
        }

        var averageMovement = GetAverageMovementPerTurn(player.LocomotiveType);
        var firstTurnMovement = IsThisTurnsMovementKnown(player) ? CurrentTurn.MovementRemaining : averageMovement;
        int TurnsFor(int segmentCount) => segmentCount <= firstTurnMovement
            ? 1
            : 1 + (int)Math.Ceiling((segmentCount - firstTurnMovement) / (double)averageMovement);

        var nodeIds = new List<string> { startNodeId };
        var segments = new List<RouteSegment>();
        var usedSegments = new HashSet<SegmentKey>();
        void Append(Route leg)
        {
            nodeIds.AddRange(leg.NodeIds.Skip(1));
            segments.AddRange(leg.Segments);
            usedSegments.UnionWith(leg.Segments.SelectMany(segment => TrackOf(segment.FromNodeId, segment.ToNodeId, segment.RailroadIndex)));
        }

        while (remaining.Count > 0)
        {
            var fromNodeId = nodeIds[^1];
            var isFirstLeg = segments.Count == 0;
            (Route Leg, int Turns)? best = null;
            foreach (var target in remaining)
            {
                var leg = isFirstLeg
                    ? FindCheapestRoute(fromNodeId, target.CurrentNodeId!, player, extraTurnWeight: _settings.RoverCash)
                    : FindCheapestRoute(fromNodeId, target.CurrentNodeId!, player, usedSegments, startsNextTurn: true, extraTurnWeight: _settings.RoverCash);
                if (leg is null
                    || leg.Segments.Count == 0
                    || !string.Equals(leg.NodeIds[^1], target.CurrentNodeId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var turns = TurnsFor(segments.Count + leg.Segments.Count);
                if (best is null || turns < best.Value.Turns || (turns == best.Value.Turns && leg.TotalCost < best.Value.Leg.TotalCost))
                {
                    best = (leg, turns);
                }
            }

            if (best is null)
            {
                break;
            }

            Append(best.Value.Leg);
            var caughtNodeIds = best.Value.Leg.NodeIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
            remaining.RemoveAll(candidate => caughtNodeIds.Contains(candidate.CurrentNodeId!));
        }

        if (segments.Count == 0)
        {
            return null;
        }

        if (!string.Equals(nodeIds[^1], destNodeId, StringComparison.OrdinalIgnoreCase)
            && FindCheapestRoute(nodeIds[^1], destNodeId, player, usedSegments, startsNextTurn: true) is { Segments.Count: > 0 } trip
            && string.Equals(trip.NodeIds[^1], destNodeId, StringComparison.OrdinalIgnoreCase))
        {
            Append(trip);
        }

        return new Route(nodeIds, segments, PriceRoute(segments, player, GetFeeGroupsOwedThisTurn(player), firstTurnMovement, averageMovement));
    }

    /// <summary>Whether <paramref name="player"/> can get from one node to another without reusing track this trip.</summary>
    private bool IsReachableOnUnusedTrack(Player player, string fromNodeId, string toNodeId)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fromNodeId };
        var queue = new Queue<string>();
        queue.Enqueue(fromNodeId);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (string.Equals(current, toNodeId, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (!_adjacency.TryGetValue(current, out var edges))
            {
                continue;
            }

            foreach (var edge in edges)
            {
                if (!edge.UsesAny(player.UsedSegments)
                    && visited.Add(edge.ToNodeId))
                {
                    queue.Enqueue(edge.ToNodeId);
                }
            }
        }

        return false;
    }

    /// <summary>The declared opponents riding <paramref name="route"/> would rover, in the order it reaches them.</summary>
    public IReadOnlyList<Player> GetPlayersRoveredBy(int playerIndex, Route route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (playerIndex < 0 || playerIndex >= Players.Count)
            throw new ArgumentOutOfRangeException(nameof(playerIndex));

        var player = Players[playerIndex];
        var positions = route.NodeIds.Skip(1).ToList();
        return Players
            .Where(candidate => candidate != player && candidate.HasDeclared && !string.IsNullOrWhiteSpace(candidate.CurrentNodeId))
            .Select(candidate => (Player: candidate, Position: positions.FindIndex(nodeId => string.Equals(nodeId, candidate.CurrentNodeId, StringComparison.OrdinalIgnoreCase))))
            .Where(entry => entry.Position >= 0)
            .OrderBy(entry => entry.Position)
            .Select(entry => entry.Player)
            .ToList();
    }

    /// <summary>
    /// How the fee rules apply to each segment of a route the player is about to ride: where each turn starts (this
    /// turn's known roll, then average turns) and the fee each segment adds.
    /// </summary>
    public IReadOnlyList<RouteSegmentCost> GetRouteSegmentCosts(int playerIndex, Route route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (playerIndex < 0 || playerIndex >= Players.Count)
            throw new ArgumentOutOfRangeException(nameof(playerIndex));

        var player = Players[playerIndex];
        var futureTurnMovementCapacity = GetAverageMovementPerTurn(player.LocomotiveType);
        var thisTurnIsKnown = IsThisTurnsMovementKnown(player);
        return CostRouteSegments(
            route.Segments,
            player,
            thisTurnIsKnown ? GetFeeGroupsOwedThisTurn(player) : 0,
            thisTurnIsKnown ? CurrentTurn.MovementRemaining : futureTurnMovementCapacity,
            futureTurnMovementCapacity);
    }

    /// <summary>
    /// For a route the active player rides this turn: whether it reaches their destination where only opponents'
    /// railroads lead away, and if so whether a bonus gets them off. A Superchief arriving within its white dice
    /// knows its red die; an Express or Freight bonus die is rolled after arriving.
    /// </summary>
    public ArrivalBonus GetArrivalBonus(int playerIndex, Route route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (playerIndex < 0 || playerIndex >= Players.Count)
            throw new ArgumentOutOfRangeException(nameof(playerIndex));

        var player = Players[playerIndex];
        if (!IsThisTurnsMovementKnown(player)
            || player.Destination is null
            || route.Segments.Count == 0
            || route.Segments.Count > CurrentTurn.MovementRemaining
            || FindCityNodeId(player.Destination) is not { } destinationNodeId
            || !string.Equals(route.NodeIds[^1], destinationNodeId, StringComparison.OrdinalIgnoreCase))
        {
            return ArrivalBonus.None;
        }

        var arrivalState = new RoutePlanningState(
            destinationNodeId,
            route.Segments[^1].RailroadIndex,
            0,
            KeepsGrandfather: KeepsGrandfatherAfter(player, route.Segments));
        if (CalculateDestinationExitCost(player, arrivalState, GetAverageMovementPerTurn(player.LocomotiveType), Stopwatch.StartNew()) <= 0)
        {
            return ArrivalBonus.None;
        }

        if (player.LocomotiveType == LocomotiveType.Superchief
            && CurrentTurn.DiceResult is { RedDie: int redDie } dice
            && dice.WhiteDice.Sum() > 0)
        {
            var movementUsed = Math.Max(0, CurrentTurn.MovementAllowance - CurrentTurn.MovementRemaining);
            return movementUsed + route.Segments.Count <= dice.WhiteDice.Sum()
                && CalculateMinimumBonusOutSegments(player, arrivalState, Stopwatch.StartNew()) is int escape
                && redDie >= escape
                    ? ArrivalBonus.GetsOff
                    : ArrivalBonus.None;
        }

        return CurrentTurn.BonusRollAvailable ? ArrivalBonus.Possible : ArrivalBonus.None;
    }

    /// <summary>
    /// Arriving at <paramref name="nodeId"/> on <paramref name="railroadIndex"/> by a route not known here: a railroad
    /// the player is grandfathered on is taken to be the only one the route rode.
    /// </summary>
    private static RoutePlanningState ArrivalStateOn(Player player, string nodeId, int railroadIndex)
    {
        return new RoutePlanningState(
            nodeId,
            railroadIndex,
            0,
            KeepsGrandfather: player.GrandfatheredRailroadFees.ContainsKey(railroadIndex));
    }

    /// <summary>Whether the player is still grandfathered on the last railroad of <paramref name="segments"/> after riding them.</summary>
    private static bool KeepsGrandfatherAfter(Player player, IReadOnlyList<RouteSegment> segments)
    {
        var state = new RoutePlanningState(string.Empty, LastRailroadIndex: -1, PointsLeftInCurrentTurn: 0);
        foreach (var segment in segments)
        {
            state = state with
            {
                LastRailroadIndex = segment.RailroadIndex,
                KeepsGrandfather = IsGrandfatheredFrom(player, state, segment.RailroadIndex)
            };
        }

        return state.KeepsGrandfather;
    }

    private bool IsThisTurnsMovementKnown(Player player)
    {
        return player == CurrentTurn.ActivePlayer
            && CurrentTurn.Phase == TurnPhase.Move
            && CurrentTurn.MovementRemaining > 0;
    }

    /// <summary>
    /// With this turn's roll known, near a destination reached over opponents' railroads: lays up on friendly or public
    /// track instead when that's expected to cost less in fees (see <see cref="DestinationApproachPlanner"/>).
    /// </summary>
    private Route ApplyDestinationApproach(Player player, string startNodeId, string destNodeId, Route route)
    {
        if (player != CurrentTurn.ActivePlayer || CurrentTurn.Phase != TurnPhase.Move || CurrentTurn.MovementRemaining <= 0)
        {
            if (player == CurrentTurn.ActivePlayer)
            {
                LastApproachDecision = null;
            }

            return route;
        }

        var futureTurnMovementCapacity = GetAverageMovementPerTurn(player.LocomotiveType);
        var feeGroupsOwedThisTurn = GetFeeGroupsOwedThisTurn(player);
        // Each step is known by the pip it rides; its track is what can't be ridden twice.
        var trackBySegmentKey = new Dictionary<string, IReadOnlyList<SegmentKey>>(StringComparer.OrdinalIgnoreCase);

        ApproachStep ToStep(string fromNodeId, string toNodeId, int railroadIndex)
        {
            var text = new SegmentKey(fromNodeId, toNodeId, railroadIndex).ToString();
            trackBySegmentKey.TryAdd(text, TrackOf(fromNodeId, toNodeId, railroadIndex));
            return new ApproachStep(toNodeId, railroadIndex, text);
        }

        IReadOnlyList<ApproachStep>? FindContinuation(string fromNodeId, IReadOnlyCollection<string> extraUsedSegmentKeys)
        {
            var extraUsedSegments = extraUsedSegmentKeys.SelectMany(key => trackBySegmentKey[key]).ToHashSet();
            var continuation = FindCheapestRoute(fromNodeId, destNodeId, player, extraUsedSegments, startsNextTurn: true);
            return continuation?.Segments.Select(segment => ToStep(segment.FromNodeId, segment.ToNodeId, segment.RailroadIndex)).ToList();
        }

        var exitCosts = new Dictionary<int, int>();
        var bonusOutSegments = new Dictionary<int, int?>();
        var frontRunnerIndex = FindFrontRunner(player);
        var decision = DestinationApproachPlanner.Evaluate(new DestinationApproachRequest
        {
            StartNodeId = startNodeId,
            DestinationNodeId = destNodeId,
            LocomotiveType = player.LocomotiveType,
            MovementRemaining = CurrentTurn.MovementRemaining,
            MovementUsed = Math.Max(0, CurrentTurn.MovementAllowance - CurrentTurn.MovementRemaining),
            WhiteDiceTotal = CurrentTurn.DiceResult?.WhiteDice.Sum() ?? 0,
            RedDie = CurrentTurn.DiceResult?.RedDie,
            BonusRollPending = CurrentTurn.BonusRollAvailable,
            FeeGroupsPaidThisTurn = feeGroupsOwedThisTurn,
            Cash = player.Cash - CalculatePendingFeeAmount(player),
            ArrivalPayout = GetTripPayout(player),
            GoRoute = route.Segments.Select(segment => ToStep(segment.FromNodeId, segment.ToNodeId, segment.RailroadIndex)).ToList(),
            GetEdges = nodeId => _adjacency.TryGetValue(nodeId, out var edges)
                ? edges.Select(edge => ToStep(edge.FromNodeId, edge.ToNodeId, edge.RailroadIndex))
                : [],
            IsSegmentUsed = segmentKey => trackBySegmentKey[segmentKey].Any(player.UsedSegments.Contains),
            SharesTrack = (left, right) => trackBySegmentKey[left].Any(trackBySegmentKey[right].Contains),
            IsOpponentRailroad = railroadIndex => IsUnfriendlyRailroadForPlayer(player, railroadIndex),
            // A fee to the front runner counts for more, as in the route search.
            ResolveFee = railroadIndex => RailroadsByIndex.TryGetValue(railroadIndex, out var railroad)
                ? GetTraversalFee(player, railroad) is var fee && fee > 0 && railroad.Owner?.Index == frontRunnerIndex
                    ? fee + RoutePlanningFrontRunnerFeeSurcharge
                    : fee
                : 0,
            ResolveFeeGroupFlag = railroadIndex => RailroadsByIndex.TryGetValue(railroadIndex, out var railroad)
                ? RouteFeeGroups.ToFlag(GetFeeGroup(player, railroad))
                : 0,
            FindContinuation = FindContinuation,
            // Each lookup gets its own time limit: sharing one let the continuation searches use it up, so options
            // priced later saw no way off the destination.
            DestinationExitCost = railroadIndex =>
            {
                if (!exitCosts.TryGetValue(railroadIndex, out var exitCost))
                {
                    exitCost = CalculateDestinationExitCost(player, ArrivalStateOn(player, destNodeId, railroadIndex), futureTurnMovementCapacity, Stopwatch.StartNew());
                    // No way off but the arrival railroad: that's one more fee to its owner.
                    exitCosts[railroadIndex] = exitCost = exitCost >= int.MaxValue / 8 && RailroadsByIndex.TryGetValue(railroadIndex, out var railroad)
                        ? GetTraversalFee(player, railroad)
                        : exitCost;
                }

                return exitCost;
            },
            MinimumBonusOutSegments = railroadIndex =>
            {
                if (!bonusOutSegments.TryGetValue(railroadIndex, out var segments))
                {
                    bonusOutSegments[railroadIndex] = segments = CalculateMinimumBonusOutSegments(player, ArrivalStateOn(player, destNodeId, railroadIndex), Stopwatch.StartNew());
                }

                return segments;
            },
            AverageMovementPerTurn = futureTurnMovementCapacity
        });

        LastApproachDecision = decision;
        return decision.LayUp ? BuildLayUpRoute(player, startNodeId, decision) : route;
    }

    /// <summary>The route that lays up as <paramref name="decision"/> found: this turn's walk, then on to the destination.</summary>
    private Route BuildLayUpRoute(Player player, string startNodeId, DestinationApproachDecision decision)
    {
        var nodeIds = new List<string> { startNodeId };
        var segments = new List<RouteSegment>();
        foreach (var step in decision.LayUpSteps.Concat(decision.ContinuationSteps))
        {
            segments.Add(new RouteSegment { FromNodeId = nodeIds[^1], ToNodeId = step.ToNodeId, RailroadIndex = step.RailroadIndex });
            nodeIds.Add(step.ToNodeId);
        }

        return new Route(
            nodeIds,
            segments,
            PriceRoute(segments, player, GetFeeGroupsOwedThisTurn(player), CurrentTurn.MovementRemaining, GetAverageMovementPerTurn(player.LocomotiveType)));
    }

    /// <summary>What the player collects on reaching their destination from where this trip started; 0 when the chart has no payout.</summary>
    private int GetTripPayout(Player player)
    {
        var tripOriginCity = player.TripOriginCity ?? player.CurrentCity;
        return player.Destination is { PayoutIndex: int destinationPayoutIndex }
            && tripOriginCity.PayoutIndex is int originPayoutIndex
            && MapDefinition.TryGetPayout(originPayoutIndex, destinationPayoutIndex, out var payout)
                ? payout
                : 0;
    }

    /// <summary>Fee groups the active player already owes this turn, such as the railroad they arrived on before a bonus move.</summary>
    private int GetFeeGroupsOwedThisTurn(Player player)
    {
        return player == CurrentTurn.ActivePlayer
            ? CurrentTurn.RailroadsRiddenThisTurn
                .Where(RailroadsByIndex.ContainsKey)
                .Aggregate(0, (paid, railroadIndex) => paid | RouteFeeGroups.ToFlag(GetFeeGroup(player, RailroadsByIndex[railroadIndex])))
            : 0;
    }

    /// <summary>
    /// Saves a route as the active player's planned path.
    /// </summary>
    public void SaveRoute(Route route)
    {
        ArgumentNullException.ThrowIfNull(route);

        var player = CurrentTurn.ActivePlayer;
        if (player.Destination == null)
            throw new InvalidOperationException("No destination assigned.");

        player.ActiveRoute = route;
        player.RouteProgressIndex = 0;
    }

    /// <summary>
    /// Purchases an unowned railroad for the active player.
    /// </summary>
    public void BuyRailroad(Railroad railroad)
    {
        EnsureInProgress();

        if (CurrentTurn.Phase != TurnPhase.Purchase)
            throw new InvalidOperationException("Not in Purchase phase.");

        ArgumentNullException.ThrowIfNull(railroad);

        if (railroad.Owner != null)
            throw new InvalidOperationException("Railroad is already owned.");
        if (railroad.IsPublic)
            throw new InvalidOperationException("Public railroads cannot be purchased.");

        var player = CurrentTurn.ActivePlayer;
        if (player.Cash < railroad.PurchasePrice)
            throw new InvalidOperationException("Insufficient funds.");

        player.Cash -= railroad.PurchasePrice;
        railroad.Owner = player;
        player.OwnedRailroads.Add(railroad);
        UpdateGrandfatheringForOwnershipChange(railroad.Index, previousOwner: null, newOwner: player);
        CurrentTurn.ArrivalResolution = null;

        CheckAllRailroadsSold();

        ContinueAfterPurchase(player);
    }

    /// <summary>
    /// Upgrades the active player's locomotive type.
    /// </summary>
    public void UpgradeLocomotive(LocomotiveType target)
    {
        EnsureInProgress();

        if (CurrentTurn.Phase != TurnPhase.Purchase)
            throw new InvalidOperationException("Not in Purchase phase.");

        var player = CurrentTurn.ActivePlayer;

        int cost = GetUpgradeCost(player.LocomotiveType, target, _settings);
        if (cost < 0)
            throw new InvalidOperationException("Invalid upgrade path.");
        if (player.Cash < cost)
            throw new InvalidOperationException("Insufficient funds.");

        var oldType = player.LocomotiveType;
        player.Cash -= cost;
        player.LocomotiveType = target;
        CurrentTurn.ArrivalResolution = null;

        LocomotiveUpgraded?.Invoke(this, new LocomotiveUpgradedEventArgs(player, oldType, target));

        ContinueAfterPurchase(player);
    }

    /// <summary>
    /// Initiates an auction for a railroad owned by the active player.
    /// </summary>
    public void AuctionRailroad(Railroad railroad)
    {
        EnsureInProgress();

        if (CurrentTurn.Phase != TurnPhase.Purchase && CurrentTurn.Phase != TurnPhase.UseFees)
            throw new InvalidOperationException("Cannot auction in current phase.");

        ArgumentNullException.ThrowIfNull(railroad);

        if (railroad.Owner != CurrentTurn.ActivePlayer)
            throw new InvalidOperationException("Player does not own this railroad.");

        var eligibleBidders = Players.Where(p => p.IsActive && p != CurrentTurn.ActivePlayer).ToList();
        int startingPrice = railroad.PurchasePrice / 2;
        var orderedParticipants = eligibleBidders
            .OrderBy(player => (player.Index - CurrentTurn.ActivePlayer.Index + Players.Count) % Players.Count)
            .Select(player => new AuctionParticipant
            {
                PlayerIndex = player.Index,
                PlayerName = player.Name,
                CashOnHand = player.Cash,
                LastBidAmount = null,
                IsEligible = player.Cash >= startingPrice,
                HasDroppedOut = player.Cash < startingPrice,
                HasPassedThisRound = false,
                LastAction = player.Cash >= startingPrice
                    ? AuctionParticipantAction.None
                    : AuctionParticipantAction.AutoDropOut
            })
            .ToList();

        orderedParticipants = UpdateAuctionParticipantAffordability(orderedParticipants, startingPrice, leaderPlayerIndex: null);

        CurrentTurn.SelectedRailroadForSaleIndex = railroad.Index;
        CurrentTurn.AuctionState = new AuctionState
        {
            RailroadIndex = railroad.Index,
            RailroadName = railroad.Name,
            SellerPlayerIndex = CurrentTurn.ActivePlayer.Index,
            SellerPlayerName = CurrentTurn.ActivePlayer.Name,
            StartingPrice = startingPrice,
            CurrentBid = 0,
            LastBidderPlayerIndex = null,
            CurrentBidderPlayerIndex = GetNextOpenParticipantIndex(orderedParticipants, CurrentTurn.ActivePlayer.Index),
            RoundNumber = 1,
            ConsecutiveNoBidTurnCount = 0,
            Status = AuctionStatus.Open,
            Participants = orderedParticipants
        };

        if (!orderedParticipants.Any(participant => participant.IsEligible && !participant.HasDroppedOut))
        {
            CompleteAuctionWithBankFallback(railroad);
            return;
        }

        AuctionStarted?.Invoke(this, new AuctionStartedEventArgs(
            railroad,
            eligibleBidders.Where(player => player.Cash >= startingPrice).ToList()));
    }

    public void SubmitAuctionBid(Railroad railroad, Player bidder, int winningBid)
    {
        EnsureInProgress();
        ArgumentNullException.ThrowIfNull(railroad);
        ArgumentNullException.ThrowIfNull(bidder);

        var auctionState = RequireOpenAuctionState(railroad);
        RequireCurrentAuctionParticipant(auctionState, bidder);

        if (winningBid > bidder.Cash)
        {
            DropOutOfAuction(railroad, bidder, automatic: true);
            return;
        }

        int requiredBid = auctionState.CurrentBid > 0
            ? auctionState.CurrentBid + AuctionBidIncrement
            : auctionState.StartingPrice;
        if (winningBid < requiredBid || (winningBid - requiredBid) % AuctionBidIncrement != 0)
            throw new InvalidOperationException($"Bid must be at least {requiredBid} and increase in increments of {AuctionBidIncrement}.");

        var updatedParticipants = auctionState.Participants
            .Select(participant => new AuctionParticipant
            {
                PlayerIndex = participant.PlayerIndex,
                PlayerName = participant.PlayerName,
                CashOnHand = Players[participant.PlayerIndex].Cash,
                LastBidAmount = participant.PlayerIndex == bidder.Index ? winningBid : participant.LastBidAmount,
                IsEligible = participant.IsEligible,
                HasDroppedOut = participant.HasDroppedOut,
                HasPassedThisRound = false,
                LastAction = participant.PlayerIndex == bidder.Index ? AuctionParticipantAction.Bid : AuctionParticipantAction.None
            })
            .ToList();

        updatedParticipants = UpdateAuctionParticipantAffordability(
            updatedParticipants,
            winningBid + AuctionBidIncrement,
            bidder.Index);

        var updatedAuctionState = new AuctionState
        {
            RailroadIndex = auctionState.RailroadIndex,
            RailroadName = auctionState.RailroadName,
            SellerPlayerIndex = auctionState.SellerPlayerIndex,
            SellerPlayerName = auctionState.SellerPlayerName,
            StartingPrice = auctionState.StartingPrice,
            CurrentBid = winningBid,
            LastBidderPlayerIndex = bidder.Index,
            CurrentBidderPlayerIndex = GetNextOpenParticipantIndex(updatedParticipants, bidder.Index),
            RoundNumber = auctionState.RoundNumber,
            ConsecutiveNoBidTurnCount = 0,
            Status = AuctionStatus.Open,
            Participants = updatedParticipants
        };

        CurrentTurn.AuctionState = updatedAuctionState;
        EvaluateAuctionCompletion(railroad);
    }

    public void PassAuctionTurn(Railroad railroad, Player player)
    {
        EnsureInProgress();
        ArgumentNullException.ThrowIfNull(railroad);
        ArgumentNullException.ThrowIfNull(player);

        var auctionState = RequireOpenAuctionState(railroad);
        RequireCurrentAuctionParticipant(auctionState, player);

        var updatedParticipants = auctionState.Participants
            .Select(participant => new AuctionParticipant
            {
                PlayerIndex = participant.PlayerIndex,
                PlayerName = participant.PlayerName,
                CashOnHand = Players[participant.PlayerIndex].Cash,
                LastBidAmount = participant.LastBidAmount,
                IsEligible = participant.IsEligible,
                HasDroppedOut = participant.HasDroppedOut,
                HasPassedThisRound = participant.PlayerIndex == player.Index || participant.HasPassedThisRound,
                LastAction = participant.PlayerIndex == player.Index ? AuctionParticipantAction.Pass : participant.LastAction
            })
            .ToList();

        updatedParticipants = UpdateAuctionParticipantAffordability(
            updatedParticipants,
            auctionState.CurrentBid > 0 ? auctionState.CurrentBid + AuctionBidIncrement : auctionState.StartingPrice,
            auctionState.LastBidderPlayerIndex);

        CurrentTurn.AuctionState = new AuctionState
        {
            RailroadIndex = auctionState.RailroadIndex,
            RailroadName = auctionState.RailroadName,
            SellerPlayerIndex = auctionState.SellerPlayerIndex,
            SellerPlayerName = auctionState.SellerPlayerName,
            StartingPrice = auctionState.StartingPrice,
            CurrentBid = auctionState.CurrentBid,
            LastBidderPlayerIndex = auctionState.LastBidderPlayerIndex,
            CurrentBidderPlayerIndex = GetNextOpenParticipantIndex(updatedParticipants, player.Index),
            RoundNumber = auctionState.RoundNumber,
            ConsecutiveNoBidTurnCount = auctionState.ConsecutiveNoBidTurnCount + 1,
            Status = AuctionStatus.Open,
            Participants = updatedParticipants
        };

        EvaluateAuctionCompletion(railroad);
    }

    public void DropOutOfAuction(Railroad railroad, Player player, bool automatic = false)
    {
        EnsureInProgress();
        ArgumentNullException.ThrowIfNull(railroad);
        ArgumentNullException.ThrowIfNull(player);

        var auctionState = RequireOpenAuctionState(railroad);
        RequireCurrentAuctionParticipant(auctionState, player);

        var updatedParticipants = auctionState.Participants
            .Select(participant => new AuctionParticipant
            {
                PlayerIndex = participant.PlayerIndex,
                PlayerName = participant.PlayerName,
                CashOnHand = Players[participant.PlayerIndex].Cash,
                LastBidAmount = participant.LastBidAmount,
                IsEligible = participant.IsEligible,
                HasDroppedOut = participant.PlayerIndex == player.Index || participant.HasDroppedOut,
                HasPassedThisRound = participant.HasPassedThisRound,
                LastAction = participant.PlayerIndex == player.Index
                    ? (automatic ? AuctionParticipantAction.AutoDropOut : AuctionParticipantAction.DropOut)
                    : participant.LastAction
            })
            .ToList();

                updatedParticipants = UpdateAuctionParticipantAffordability(
                    updatedParticipants,
                    auctionState.CurrentBid > 0 ? auctionState.CurrentBid + AuctionBidIncrement : auctionState.StartingPrice,
                    auctionState.LastBidderPlayerIndex);

        CurrentTurn.AuctionState = new AuctionState
        {
            RailroadIndex = auctionState.RailroadIndex,
            RailroadName = auctionState.RailroadName,
            SellerPlayerIndex = auctionState.SellerPlayerIndex,
            SellerPlayerName = auctionState.SellerPlayerName,
            StartingPrice = auctionState.StartingPrice,
            CurrentBid = auctionState.CurrentBid,
            LastBidderPlayerIndex = auctionState.LastBidderPlayerIndex,
            CurrentBidderPlayerIndex = GetNextOpenParticipantIndex(updatedParticipants, player.Index),
            RoundNumber = auctionState.RoundNumber,
            ConsecutiveNoBidTurnCount = auctionState.ConsecutiveNoBidTurnCount + 1,
            Status = AuctionStatus.Open,
            Participants = updatedParticipants
        };

        EvaluateAuctionCompletion(railroad);
    }

    /// <summary>
    /// Resolves an auction with a winning bid.
    /// </summary>
    public void ResolveAuction(Railroad railroad, Player? winner, int winningBid)
    {
        EnsureInProgress();
        ArgumentNullException.ThrowIfNull(railroad);

        var previousOwner = railroad.Owner;

        if (winner != null && winningBid > 0)
        {
            // Transfer ownership
            if (winner.Cash < winningBid)
                throw new InvalidOperationException("Winner has insufficient funds for bid.");

            winner.Cash -= winningBid;
            if (previousOwner != null)
            {
                previousOwner.Cash += winningBid;
                previousOwner.OwnedRailroads.Remove(railroad);
            }
            railroad.Owner = winner;
            winner.OwnedRailroads.Add(railroad);
        }
        else
        {
            // No winner — railroad returns to bank
            if (previousOwner != null)
            {
                previousOwner.OwnedRailroads.Remove(railroad);
            }
            railroad.Owner = null;
        }

        UpdateGrandfatheringForOwnershipChange(railroad.Index, previousOwner, railroad.Owner);

        CheckAllRailroadsSold();
        AuctionCompleted?.Invoke(this, new AuctionCompletedEventArgs(railroad, winner, winningBid));
    }

    /// <summary>
    /// Sells an owned railroad directly to the bank during forced fee resolution.
    /// </summary>
    public void SellRailroadToBank(Railroad railroad)
    {
        EnsureInProgress();
        ArgumentNullException.ThrowIfNull(railroad);

        if (CurrentTurn.Phase != TurnPhase.UseFees)
            throw new InvalidOperationException("Railroads can only be sold to the bank during UseFees.");

        if (CurrentTurn.ForcedSaleState is null && CurrentTurn.PendingFeeAmount <= 0)
            throw new InvalidOperationException("A railroad can only be sold to the bank during forced sale.");

        var player = CurrentTurn.ActivePlayer;
        if (railroad.Owner != player)
            throw new InvalidOperationException("Player does not own this railroad.");

        int salePrice = railroad.PurchasePrice / 2;

        player.Cash += salePrice;
        player.OwnedRailroads.Remove(railroad);
        var previousOwner = railroad.Owner;
        railroad.Owner = null;

        UpdateGrandfatheringForOwnershipChange(railroad.Index, previousOwner, newOwner: null);
        CheckAllRailroadsSold();

        var amountOwed = CurrentTurn.PendingFeeAmount > 0
            ? CurrentTurn.PendingFeeAmount
            : CalculatePendingFeeAmount(player);
        var previousSalesCompletedCount = CurrentTurn.ForcedSaleState?.SalesCompletedCount ?? 0;

        CurrentTurn.AuctionState = null;
        CurrentTurn.SelectedRailroadForSaleIndex = player.OwnedRailroads
            .OrderBy(ownedRailroad => ownedRailroad.Name, StringComparer.OrdinalIgnoreCase)
            .Select(ownedRailroad => (int?)ownedRailroad.Index)
            .FirstOrDefault();
        CurrentTurn.ForcedSaleState = new ForcedSaleState
        {
            AmountOwed = amountOwed,
            CashBeforeFees = CurrentTurn.ForcedSaleState?.CashBeforeFees ?? player.Cash - salePrice,
            CashAfterLastSale = player.Cash,
            SalesCompletedCount = previousSalesCompletedCount + 1,
            CanPayNow = player.Cash >= amountOwed,
            EliminationTriggered = false
        };

        if (player.Cash >= amountOwed)
        {
            ResolveUseFees();
            return;
        }

        if (player.OwnedRailroads.Count == 0)
        {
            EliminatePlayerForUnpaidFees(
                player,
                amountOwed,
                CurrentTurn.ForcedSaleState.CashBeforeFees,
                CurrentTurn.ForcedSaleState.SalesCompletedCount);
        }
    }

    /// <summary>
    /// Skips purchase opportunity and advances to fee resolution.
    /// </summary>
    public void DeclinePurchase()
    {
        EnsureInProgress();

        if (CurrentTurn.Phase != TurnPhase.Purchase)
            throw new InvalidOperationException("Not in Purchase phase.");

        CurrentTurn.ArrivalResolution = null;
        ContinueAfterPurchase(CurrentTurn.ActivePlayer);
    }

    /// <summary>
    /// Ends the current turn and advances to the next player.
    /// </summary>
    public void EndTurn()
    {
        EnsureInProgress();

        if (CurrentTurn.Phase != TurnPhase.EndTurn)
            throw new InvalidOperationException("Not in EndTurn phase.");

        // Clear turn-specific tracking
        CurrentTurn.RailroadsRiddenThisTurn.Clear();
        CurrentTurn.RailroadsRequiringFullOwnerRateThisTurn.Clear();
        CurrentTurn.ReducedRailroadFeesThisTurn.Clear();
        CurrentTurn.DiceResult = null;
        CurrentTurn.MovementAllowance = 0;
        CurrentTurn.MovementRemaining = 0;
        CurrentTurn.BonusRollAvailable = false;
        CurrentTurn.ArrivalResolution = null;
        CurrentTurn.PendingHomeCityChoice = null;
        CurrentTurn.PendingHomeSwap = null;
        ClearForcedSaleContext();

        // Find next active player
        int currentIndex = CurrentTurn.ActivePlayer.Index;
        int nextIndex = currentIndex;
        do
        {
            nextIndex = (nextIndex + 1) % Players.Count;
        }
        while (!Players[nextIndex].IsActive && nextIndex != currentIndex);

        if (nextIndex == currentIndex && !Players[nextIndex].IsActive)
        {
            // No active players — shouldn't happen normally
            return;
        }

        var nextPlayer = Players[nextIndex];
        CurrentTurn.ActivePlayer = nextPlayer;
        CurrentTurn.TurnNumber++;

        PrepareTurnForActivePlayer(nextPlayer);

        TurnStarted?.Invoke(this, new TurnStartedEventArgs(nextPlayer, CurrentTurn.TurnNumber));
    }

    #endregion

    #region Statistics

    private void CountDestinationDraw(CityDefinition city)
    {
        Statistics.DestinationDraws[city.Name] = Statistics.DestinationDraws.GetValueOrDefault(city.Name) + 1;
    }

    /// <summary>Credits an owner's fee to the railroads ridden at the rate that set it, in whole dollars; the first takes any remainder.</summary>
    private void CreditRailroadFees(FeeBucket feeBucket)
    {
        var credited = feeBucket.RailroadRates
            .Where(entry => entry.Value == feeBucket.FeeAmount)
            .Select(entry => entry.Key)
            .Order()
            .ToList();
        for (var index = 0; index < credited.Count; index++)
        {
            var share = feeBucket.FeeAmount / credited.Count + (index == 0 ? feeBucket.FeeAmount % credited.Count : 0);
            Statistics.RailroadFeesCollected[credited[index]] = Statistics.RailroadFeesCollected.GetValueOrDefault(credited[index]) + share;
        }
    }

    /// <summary>
    /// Sets the current round's net worth point from the game as it stands: a round is one turn for each player, and
    /// its point ends up being its last state. Net worth is cash, plus railroads at list price, plus the engine (the
    /// Freight everyone starts with is free).
    /// </summary>
    private void RecordNetWorth()
    {
        if (Players.Count == 0)
        {
            return;
        }

        var round = (Math.Max(1, CurrentTurn.TurnNumber) - 1) / Players.Count + 1;
        Statistics.NetWorthByRound[round] = Players
            .Select(player => player.Cash
                + player.OwnedRailroads.Sum(railroad => railroad.PurchasePrice)
                + player.LocomotiveType switch
                {
                    LocomotiveType.Express => _settings.ExpressPrice,
                    LocomotiveType.Superchief => _settings.SuperchiefPrice,
                    _ => 0
                })
            .ToList();
    }

    #endregion

    #region Snapshot/Persistence

    /// <summary>
    /// Creates a serializable snapshot of all game state.
    /// </summary>
    public GameState ToSnapshot()
    {
        var snapshot = new GameState
        {
            GameStatus = GameStatus.ToString(),
            TurnNumber = CurrentTurn.TurnNumber,
            ActivePlayerIndex = CurrentTurn.ActivePlayer.Index,
            AllRailroadsSold = AllRailroadsSold,
            WinnerIndex = Winner?.Index,
            Turn = new TurnState
            {
                Phase = CurrentTurn.Phase.ToString(),
                MovementAllowance = CurrentTurn.MovementAllowance,
                MovementRemaining = CurrentTurn.MovementRemaining,
                BonusRollAvailable = CurrentTurn.BonusRollAvailable,
                PendingFeeAmount = CurrentTurn.PendingFeeAmount,
                SelectedRailroadForSaleIndex = CurrentTurn.SelectedRailroadForSaleIndex,
                RailroadsRiddenThisTurn = CurrentTurn.RailroadsRiddenThisTurn.ToList(),
                RailroadsRequiringFullOwnerRateThisTurn = CurrentTurn.RailroadsRequiringFullOwnerRateThisTurn.ToList(),
                ReducedRailroadFeesThisTurn = CurrentTurn.ReducedRailroadFeesThisTurn
                    .OrderBy(entry => entry.Key)
                    .Select(entry => new GrandfatheredRailroadFeeState
                    {
                        RailroadIndex = entry.Key,
                        FeeAmount = entry.Value
                    })
                    .ToList(),
                ArrivalResolution = CurrentTurn.ArrivalResolution is null
                    ? null
                    : new ArrivalResolutionState
                    {
                        PlayerIndex = CurrentTurn.ArrivalResolution.PlayerIndex,
                        DestinationCityName = CurrentTurn.ArrivalResolution.DestinationCityName,
                        PayoutAmount = CurrentTurn.ArrivalResolution.PayoutAmount,
                        CashAfterPayout = CurrentTurn.ArrivalResolution.CashAfterPayout,
                        PurchaseOpportunityAvailable = CurrentTurn.ArrivalResolution.PurchaseOpportunityAvailable,
                        Message = CurrentTurn.ArrivalResolution.Message
                    },
                ForcedSale = CurrentTurn.ForcedSaleState is null
                    ? null
                    : new ForcedSaleTurnState
                    {
                        AmountOwed = CurrentTurn.ForcedSaleState.AmountOwed,
                        CashBeforeFees = CurrentTurn.ForcedSaleState.CashBeforeFees,
                        CashAfterLastSale = CurrentTurn.ForcedSaleState.CashAfterLastSale,
                        SalesCompletedCount = CurrentTurn.ForcedSaleState.SalesCompletedCount,
                        CanPayNow = CurrentTurn.ForcedSaleState.CanPayNow,
                        EliminationTriggered = CurrentTurn.ForcedSaleState.EliminationTriggered
                    },
                Auction = CurrentTurn.AuctionState is null
                    ? null
                    : new AuctionTurnState
                    {
                        RailroadIndex = CurrentTurn.AuctionState.RailroadIndex,
                        RailroadName = CurrentTurn.AuctionState.RailroadName,
                        SellerPlayerIndex = CurrentTurn.AuctionState.SellerPlayerIndex,
                        SellerPlayerName = CurrentTurn.AuctionState.SellerPlayerName,
                        StartingPrice = CurrentTurn.AuctionState.StartingPrice,
                        CurrentBid = CurrentTurn.AuctionState.CurrentBid,
                        LastBidderPlayerIndex = CurrentTurn.AuctionState.LastBidderPlayerIndex,
                        CurrentBidderPlayerIndex = CurrentTurn.AuctionState.CurrentBidderPlayerIndex,
                        RoundNumber = CurrentTurn.AuctionState.RoundNumber,
                        ConsecutiveNoBidTurnCount = CurrentTurn.AuctionState.ConsecutiveNoBidTurnCount,
                        Status = CurrentTurn.AuctionState.Status.ToString(),
                        Participants = CurrentTurn.AuctionState.Participants
                            .Select(participant => new AuctionParticipantTurnState
                            {
                                PlayerIndex = participant.PlayerIndex,
                                PlayerName = participant.PlayerName,
                                CashOnHand = participant.CashOnHand,
                                LastBidAmount = participant.LastBidAmount,
                                IsEligible = participant.IsEligible,
                                HasDroppedOut = participant.HasDroppedOut,
                                HasPassedThisRound = participant.HasPassedThisRound,
                                LastAction = participant.LastAction.ToString()
                            })
                            .ToList()
                    },
                PendingRegionChoice = CurrentTurn.PendingRegionChoice is null
                    ? null
                    : new PendingRegionChoiceTurnState
                    {
                        PlayerIndex = CurrentTurn.PendingRegionChoice.PlayerIndex,
                        CurrentCityName = CurrentTurn.PendingRegionChoice.CurrentCityName,
                        CurrentRegionCode = CurrentTurn.PendingRegionChoice.CurrentRegionCode,
                        TriggeredByInitialRegionCode = CurrentTurn.PendingRegionChoice.TriggeredByInitialRegionCode,
                        AssignmentKind = CurrentTurn.PendingRegionChoice.AssignmentKind.ToString(),
                        EligibleRegionCodes = CurrentTurn.PendingRegionChoice.EligibleRegionCodes.ToList(),
                        EligibleCityCountsByRegion = CurrentTurn.PendingRegionChoice.EligibleCityCountsByRegion.ToDictionary(
                            entry => entry.Key,
                            entry => entry.Value,
                            StringComparer.OrdinalIgnoreCase)
                    },
                PendingHomeCityChoice = CurrentTurn.PendingHomeCityChoice is null
                    ? null
                    : new PendingHomeCityChoiceTurnState
                    {
                        PlayerIndex = CurrentTurn.PendingHomeCityChoice.PlayerIndex,
                        RegionCode = CurrentTurn.PendingHomeCityChoice.RegionCode,
                        RegionName = CurrentTurn.PendingHomeCityChoice.RegionName,
                        CurrentHomeCityName = CurrentTurn.PendingHomeCityChoice.CurrentHomeCityName,
                        EligibleCityNames = CurrentTurn.PendingHomeCityChoice.EligibleCityNames.ToList()
                    },
                PendingHomeSwap = CurrentTurn.PendingHomeSwap is null
                    ? null
                    : new PendingHomeSwapTurnState
                    {
                        PlayerIndex = CurrentTurn.PendingHomeSwap.PlayerIndex,
                        CurrentHomeCityName = CurrentTurn.PendingHomeSwap.CurrentHomeCityName,
                        FirstDestinationCityName = CurrentTurn.PendingHomeSwap.FirstDestinationCityName
                    },
                DiceResult = CurrentTurn.DiceResult != null
                    ? new DiceResultState
                    {
                        WhiteDice = CurrentTurn.DiceResult.WhiteDice,
                        RedDie = CurrentTurn.DiceResult.RedDie
                    }
                    : null
            }
        };

        // With the roll known, the active player's move is planned now, once, on the live game, and saved with it.
        if (IsThisTurnsMovementKnown(CurrentTurn.ActivePlayer) && CurrentTurn.ActivePlayer.Destination is not null)
        {
            var approachDecision = LastApproachDecision;
            try
            {
                SuggestRouteForPlayer(CurrentTurn.ActivePlayer.Index);
            }
            catch (InvalidOperationException)
            {
                LastApproachDecision = approachDecision;
            }
        }

        if (_plannedMove is { } plannedMove && plannedMove.Key == PlannedMoveKey(CurrentTurn.ActivePlayer))
        {
            snapshot.Turn.PlannedRouteKey = plannedMove.Key;
            snapshot.Turn.PlannedRouteApproach = plannedMove.Approach;
            snapshot.Turn.PlannedRoute = new RouteState
            {
                NodeIds = plannedMove.Route.NodeIds.ToList(),
                TotalCost = plannedMove.Route.TotalCost,
                Segments = plannedMove.Route.Segments.Select(segment => new RouteSegmentState
                {
                    FromNodeId = segment.FromNodeId,
                    ToNodeId = segment.ToNodeId,
                    RailroadIndex = segment.RailroadIndex
                }).ToList()
            };
        }

        foreach (var player in Players)
        {
            var ps = new PlayerState
            {
                Name = player.Name,
                Cash = player.Cash,
                TurnsTaken = player.TurnsTaken,
                FreightTurnCount = player.FreightTurnCount,
                FreightRollTotal = player.FreightRollTotal,
                ExpressTurnCount = player.ExpressTurnCount,
                ExpressRollTotal = player.ExpressRollTotal,
                SuperchiefTurnCount = player.SuperchiefTurnCount,
                SuperchiefRollTotal = player.SuperchiefRollTotal,
                BonusRollCount = player.BonusRollCount,
                BonusRollTotal = player.BonusRollTotal,
                TotalPayoffsCollected = player.TotalPayoffsCollected,
                TotalFeesPaid = player.TotalFeesPaid,
                FeesPaidToPlayers = player.FeesPaidToPlayers
                    .OrderBy(entry => entry.Key)
                    .Select(entry => new FeePaidToPlayerState
                    {
                        PlayerIndex = entry.Key,
                        Amount = entry.Value
                    })
                    .ToList(),
                TotalFeesCollected = player.TotalFeesCollected,
                TotalRailroadFaceValuePurchased = player.TotalRailroadFaceValuePurchased,
                TotalRailroadAmountPaid = player.TotalRailroadAmountPaid,
                AuctionWins = player.AuctionWins,
                AuctionBidsPlaced = player.AuctionBidsPlaced,
                RailroadsPurchasedCount = player.RailroadsPurchasedCount,
                RailroadsAuctionedCount = player.RailroadsAuctionedCount,
                RailroadsSoldToBankCount = player.RailroadsSoldToBankCount,
                DestinationCount = player.DestinationCount,
                UnfriendlyDestinationCount = player.UnfriendlyDestinationCount,
                DestinationLogEntries = player.DestinationLogEntries.ToList(),
                HomeCityName = player.HomeCity.Name,
                CurrentCityName = player.CurrentCity.Name,
                TripStartCityName = player.TripOriginCity?.Name,
                DestinationCityName = player.Destination?.Name,
                AlternateDestinationCityName = player.AlternateDestination?.Name,
                LocomotiveType = player.LocomotiveType.ToString(),
                IsActive = player.IsActive,
                IsBankrupt = player.IsBankrupt,
                HasDeclared = player.HasDeclared,
                HasResolvedHomeCityChoice = player.HasResolvedHomeCityChoice,
                HasResolvedHomeSwap = player.HasResolvedHomeSwap,
                PendingImmediateArrival = player.PendingImmediateArrival,
                OwnedRailroadIndices = player.OwnedRailroads.Select(r => r.Index).ToList(),
                GrandfatheredRailroadIndices = player.GrandfatheredRailroadIndices.OrderBy(index => index).ToList(),
                GrandfatheredRailroadFees = player.GrandfatheredRailroadFees
                    .OrderBy(entry => entry.Key)
                    .Select(entry => new GrandfatheredRailroadFeeState
                    {
                        RailroadIndex = entry.Key,
                        FeeAmount = entry.Value
                    })
                    .ToList(),
                CurrentNodeId = player.CurrentNodeId,
                RouteProgressIndex = player.RouteProgressIndex,
                UsedSegments = player.UsedSegments.Select(s => s.ToString()).ToList(),
                DistanceToDestination = GetDistanceToDestination(player)
            };

            if (player.ActiveRoute != null)
            {
                ps.ActiveRoute = new RouteState
                {
                    NodeIds = player.ActiveRoute.NodeIds.ToList(),
                    TotalCost = player.ActiveRoute.TotalCost,
                    Segments = player.ActiveRoute.Segments.Select(s => new RouteSegmentState
                    {
                        FromNodeId = s.FromNodeId,
                        ToNodeId = s.ToNodeId,
                        RailroadIndex = s.RailroadIndex
                    }).ToList()
                };

                var selectedRouteStartIndex = Math.Clamp(player.RouteProgressIndex, 0, Math.Max(0, player.ActiveRoute.NodeIds.Count - 1));
                ps.SelectedRouteNodeIds = player.ActiveRoute.NodeIds.Skip(selectedRouteStartIndex).ToList();
                ps.SelectedRouteSegmentKeys = player.ActiveRoute.Segments
                    .Skip(Math.Clamp(player.RouteProgressIndex, 0, player.ActiveRoute.Segments.Count))
                    .Select(static segment => SerializeSelectedRouteSegment(segment.FromNodeId, segment.ToNodeId, segment.RailroadIndex))
                    .ToList();

                if (ps.SelectedRouteNodeIds.Count == 0 && !string.IsNullOrWhiteSpace(player.CurrentNodeId))
                {
                    ps.SelectedRouteNodeIds.Add(player.CurrentNodeId);
                }
            }

            snapshot.Players.Add(ps);
        }

        foreach (var rr in Railroads)
        {
            snapshot.RailroadOwnership[rr.Index] = rr.Owner?.Index;
        }

        RecordNetWorth();
        snapshot.Statistics = new GameStatisticsState
        {
            DestinationDraws = new Dictionary<string, int>(Statistics.DestinationDraws, StringComparer.OrdinalIgnoreCase),
            RailroadFeesCollected = new Dictionary<int, int>(Statistics.RailroadFeesCollected),
            NetWorth = Statistics.NetWorthByRound
                .Select(entry => new NetWorthRoundState { Round = entry.Key, Values = entry.Value.ToList() })
                .ToList()
        };

        return snapshot;
    }

    /// <summary>
    /// Restores a fully functional GameEngine from a snapshot.
    /// </summary>
    public static GameEngine FromSnapshot(GameState snapshot, MapDefinition mapDefinition, IRandomProvider randomProvider, GameSettings settings)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(mapDefinition);
        ArgumentNullException.ThrowIfNull(randomProvider);
        ArgumentNullException.ThrowIfNull(settings);

        var engine = new GameEngine(mapDefinition, randomProvider, settings);

        // Restore railroads
        foreach (var rd in mapDefinition.Railroads)
        {
            int price = rd.PurchasePrice ?? GetRailroadPurchasePrice(rd.Index);
            bool isPublic = PublicRailroadIndices.Contains(rd.Index);
            engine.Railroads.Add(new Railroad(rd, price, isPublic));
        }

        // Restore players
        foreach (var ps in snapshot.Players)
        {
            var player = new Player(ps.Name, engine.Players.Count, engine._settings)
            {
                Cash = ps.Cash,
                TurnsTaken = ps.TurnsTaken,
                FreightTurnCount = ps.FreightTurnCount,
                FreightRollTotal = ps.FreightRollTotal,
                ExpressTurnCount = ps.ExpressTurnCount,
                ExpressRollTotal = ps.ExpressRollTotal,
                SuperchiefTurnCount = ps.SuperchiefTurnCount,
                SuperchiefRollTotal = ps.SuperchiefRollTotal,
                BonusRollCount = ps.BonusRollCount,
                BonusRollTotal = ps.BonusRollTotal,
                TotalPayoffsCollected = ps.TotalPayoffsCollected,
                TotalFeesPaid = ps.TotalFeesPaid,
                TotalFeesCollected = ps.TotalFeesCollected,
                TotalRailroadFaceValuePurchased = ps.TotalRailroadFaceValuePurchased,
                TotalRailroadAmountPaid = ps.TotalRailroadAmountPaid,
                AuctionWins = ps.AuctionWins,
                AuctionBidsPlaced = ps.AuctionBidsPlaced,
                RailroadsPurchasedCount = ps.RailroadsPurchasedCount,
                RailroadsAuctionedCount = ps.RailroadsAuctionedCount,
                RailroadsSoldToBankCount = ps.RailroadsSoldToBankCount,
                DestinationCount = ps.DestinationCount,
                UnfriendlyDestinationCount = ps.UnfriendlyDestinationCount,
                LocomotiveType = Enum.Parse<LocomotiveType>(ps.LocomotiveType),
                IsActive = ps.IsActive,
                IsBankrupt = ps.IsBankrupt,
                HasDeclared = ps.HasDeclared,
                HasResolvedHomeCityChoice = ps.HasResolvedHomeCityChoice,
                HasResolvedHomeSwap = ps.HasResolvedHomeSwap,
                PendingImmediateArrival = ps.PendingImmediateArrival,
                CurrentNodeId = ps.CurrentNodeId,
                RouteProgressIndex = ps.RouteProgressIndex,
                DistanceToDestination = ps.DistanceToDestination,
                // A saved distance was planned to the saved destination; games saved without one plan it again.
                DistancePlannedTo = ps.DistanceToDestination is null ? null : ps.DestinationCityName
            };

            // Resolve cities by name
            if (engine._cityByName.TryGetValue(ps.HomeCityName, out var homeCity))
                player.HomeCity = homeCity;
            if (engine._cityByName.TryGetValue(ps.CurrentCityName, out var currentCity))
                player.CurrentCity = currentCity;
            if (ps.TripStartCityName != null && engine._cityByName.TryGetValue(ps.TripStartCityName, out var tripStartCity))
                player.TripOriginCity = tripStartCity;
            if (ps.DestinationCityName != null && engine._cityByName.TryGetValue(ps.DestinationCityName, out var destCity))
                player.Destination = destCity;
            if (ps.AlternateDestinationCityName != null && engine._cityByName.TryGetValue(ps.AlternateDestinationCityName, out var alternateDestinationCity))
                player.AlternateDestination = alternateDestinationCity;

            foreach (var segStr in ps.UsedSegments)
            {
                // "4:58-4:59:17": node ids contain colons too, so the railroad follows the last one.
                var colonIndex = segStr.LastIndexOf(':');
                if (colonIndex >= 0)
                {
                    var nodePart = segStr.Substring(0, colonIndex);
                    var rrPart = segStr.Substring(colonIndex + 1);
                    var parts = nodePart.Split('-');
                    if (parts.Length == 2 && int.TryParse(rrPart, out var rrIndex))
                        player.UsedSegments.Add(new SegmentKey(parts[0], parts[1], rrIndex));
                }
                else
                {
                    var parts = segStr.Split('-');
                    if (parts.Length == 2)
                        player.UsedSegments.Add(new SegmentKey(parts[0], parts[1], -1));
                }
            }

            foreach (var railroadIndex in ps.GrandfatheredRailroadIndices)
            {
                player.GrandfatheredRailroadIndices.Add(railroadIndex);
            }

            foreach (var grandfatheredRailroadFee in ps.GrandfatheredRailroadFees)
            {
                if (grandfatheredRailroadFee.RailroadIndex < 0 || grandfatheredRailroadFee.FeeAmount <= 0)
                {
                    continue;
                }

                player.GrandfatheredRailroadIndices.Add(grandfatheredRailroadFee.RailroadIndex);
                player.GrandfatheredRailroadFees[grandfatheredRailroadFee.RailroadIndex] = grandfatheredRailroadFee.FeeAmount;
            }

            foreach (var feePaidToPlayer in ps.FeesPaidToPlayers)
            {
                if (feePaidToPlayer.PlayerIndex < 0 || feePaidToPlayer.PlayerIndex == player.Index || feePaidToPlayer.Amount <= 0)
                {
                    continue;
                }

                player.FeesPaidToPlayers[feePaidToPlayer.PlayerIndex] = feePaidToPlayer.Amount;
            }

            foreach (var destinationLogEntry in ps.DestinationLogEntries)
            {
                if (!string.IsNullOrWhiteSpace(destinationLogEntry))
                {
                    player.DestinationLogEntries.Add(destinationLogEntry);
                }
            }

            if (ps.ActiveRoute != null)
            {
                var segments = ps.ActiveRoute.Segments.Select(s => new RouteSegment
                {
                    FromNodeId = s.FromNodeId,
                    ToNodeId = s.ToNodeId,
                    RailroadIndex = s.RailroadIndex
                }).ToList();

                player.ActiveRoute = new Route(ps.ActiveRoute.NodeIds, segments, ps.ActiveRoute.TotalCost);
            }

            engine.Players.Add(player);
        }

        foreach (var kvp in snapshot.RailroadOwnership)
        {
            var rr = engine.Railroads.FirstOrDefault(r => r.Index == kvp.Key);
            if (rr != null && kvp.Value.HasValue && kvp.Value.Value < engine.Players.Count)
            {
                var owner = engine.Players[kvp.Value.Value];
                rr.Owner = owner;
                if (!owner.OwnedRailroads.Contains(rr))
                    owner.OwnedRailroads.Add(rr);
            }
        }

        engine._currentTurn = new Turn
        {
            ActivePlayer = engine.Players[snapshot.ActivePlayerIndex],
            TurnNumber = snapshot.TurnNumber,
            Phase = Enum.Parse<TurnPhase>(snapshot.Turn.Phase),
            MovementAllowance = snapshot.Turn.MovementAllowance,
            MovementRemaining = snapshot.Turn.MovementRemaining,
            BonusRollAvailable = snapshot.Turn.BonusRollAvailable,
            PendingFeeAmount = snapshot.Turn.PendingFeeAmount,
            SelectedRailroadForSaleIndex = snapshot.Turn.SelectedRailroadForSaleIndex,
            ArrivalResolution = snapshot.Turn.ArrivalResolution is null
                ? null
                : new ArrivalResolution
                {
                    PlayerIndex = snapshot.Turn.ArrivalResolution.PlayerIndex,
                    DestinationCityName = snapshot.Turn.ArrivalResolution.DestinationCityName,
                    PayoutAmount = snapshot.Turn.ArrivalResolution.PayoutAmount,
                    CashAfterPayout = snapshot.Turn.ArrivalResolution.CashAfterPayout,
                    PurchaseOpportunityAvailable = snapshot.Turn.ArrivalResolution.PurchaseOpportunityAvailable,
                    Message = snapshot.Turn.ArrivalResolution.Message
                },
            ForcedSaleState = snapshot.Turn.ForcedSale is null
                ? null
                : new ForcedSaleState
                {
                    AmountOwed = snapshot.Turn.ForcedSale.AmountOwed,
                    CashBeforeFees = snapshot.Turn.ForcedSale.CashBeforeFees,
                    CashAfterLastSale = snapshot.Turn.ForcedSale.CashAfterLastSale,
                    SalesCompletedCount = snapshot.Turn.ForcedSale.SalesCompletedCount,
                    CanPayNow = snapshot.Turn.ForcedSale.CanPayNow,
                    EliminationTriggered = snapshot.Turn.ForcedSale.EliminationTriggered
                },
            AuctionState = snapshot.Turn.Auction is null
                ? null
                : new AuctionState
                {
                    RailroadIndex = snapshot.Turn.Auction.RailroadIndex,
                    RailroadName = snapshot.Turn.Auction.RailroadName,
                    SellerPlayerIndex = snapshot.Turn.Auction.SellerPlayerIndex,
                    SellerPlayerName = snapshot.Turn.Auction.SellerPlayerName,
                    StartingPrice = snapshot.Turn.Auction.StartingPrice,
                    CurrentBid = snapshot.Turn.Auction.CurrentBid,
                    LastBidderPlayerIndex = snapshot.Turn.Auction.LastBidderPlayerIndex,
                    CurrentBidderPlayerIndex = snapshot.Turn.Auction.CurrentBidderPlayerIndex,
                    RoundNumber = snapshot.Turn.Auction.RoundNumber,
                    ConsecutiveNoBidTurnCount = snapshot.Turn.Auction.ConsecutiveNoBidTurnCount,
                    Status = Enum.TryParse<AuctionStatus>(snapshot.Turn.Auction.Status, out var parsedStatus)
                        ? parsedStatus
                        : AuctionStatus.Open,
                    Participants = snapshot.Turn.Auction.Participants
                        .Select(participant => new AuctionParticipant
                        {
                            PlayerIndex = participant.PlayerIndex,
                            PlayerName = participant.PlayerName,
                            CashOnHand = participant.CashOnHand,
                            LastBidAmount = participant.LastBidAmount,
                            IsEligible = participant.IsEligible,
                            HasDroppedOut = participant.HasDroppedOut,
                            HasPassedThisRound = participant.HasPassedThisRound,
                            LastAction = Enum.TryParse<AuctionParticipantAction>(participant.LastAction, out var parsedAction)
                                ? parsedAction
                                : AuctionParticipantAction.None
                        })
                        .ToList()
                },
            PendingRegionChoice = snapshot.Turn.PendingRegionChoice is null
                ? null
                : new PendingRegionChoice
                {
                    PlayerIndex = snapshot.Turn.PendingRegionChoice.PlayerIndex,
                    CurrentCityName = snapshot.Turn.PendingRegionChoice.CurrentCityName,
                    CurrentRegionCode = snapshot.Turn.PendingRegionChoice.CurrentRegionCode,
                    TriggeredByInitialRegionCode = snapshot.Turn.PendingRegionChoice.TriggeredByInitialRegionCode,
                    AssignmentKind = Enum.TryParse<PendingDestinationAssignmentKind>(snapshot.Turn.PendingRegionChoice.AssignmentKind, out var assignmentKind)
                        ? assignmentKind
                        : PendingDestinationAssignmentKind.NormalDestination,
                    EligibleRegionCodes = snapshot.Turn.PendingRegionChoice.EligibleRegionCodes,
                    EligibleCityCountsByRegion = snapshot.Turn.PendingRegionChoice.EligibleCityCountsByRegion
                },
            PendingHomeCityChoice = snapshot.Turn.PendingHomeCityChoice is null
                ? null
                : new PendingHomeCityChoice
                {
                    PlayerIndex = snapshot.Turn.PendingHomeCityChoice.PlayerIndex,
                    RegionCode = snapshot.Turn.PendingHomeCityChoice.RegionCode,
                    RegionName = snapshot.Turn.PendingHomeCityChoice.RegionName,
                    CurrentHomeCityName = snapshot.Turn.PendingHomeCityChoice.CurrentHomeCityName,
                    EligibleCityNames = snapshot.Turn.PendingHomeCityChoice.EligibleCityNames
                },
            PendingHomeSwap = snapshot.Turn.PendingHomeSwap is null
                ? null
                : new PendingHomeSwap
                {
                    PlayerIndex = snapshot.Turn.PendingHomeSwap.PlayerIndex,
                    CurrentHomeCityName = snapshot.Turn.PendingHomeSwap.CurrentHomeCityName,
                    FirstDestinationCityName = snapshot.Turn.PendingHomeSwap.FirstDestinationCityName
                }
        };

        if (snapshot.Turn.DiceResult != null)
        {
            engine._currentTurn.DiceResult = new DiceResult(
                snapshot.Turn.DiceResult.WhiteDice,
                snapshot.Turn.DiceResult.RedDie);
        }

        foreach (var rrIdx in snapshot.Turn.RailroadsRiddenThisTurn)
            engine._currentTurn.RailroadsRiddenThisTurn.Add(rrIdx);

        foreach (var rrIdx in snapshot.Turn.RailroadsRequiringFullOwnerRateThisTurn)
            engine._currentTurn.RailroadsRequiringFullOwnerRateThisTurn.Add(rrIdx);

        foreach (var reducedFee in snapshot.Turn.ReducedRailroadFeesThisTurn)
            engine._currentTurn.ReducedRailroadFeesThisTurn[reducedFee.RailroadIndex] = reducedFee.FeeAmount;

        engine._gameStatus = Enum.Parse<GameStatus>(snapshot.GameStatus);
        engine._allRailroadsSold = snapshot.AllRailroadsSold;

        if (snapshot.WinnerIndex.HasValue && snapshot.WinnerIndex.Value < engine.Players.Count)
            engine._winner = engine.Players[snapshot.WinnerIndex.Value];

        // Games saved before statistics were kept start with none.
        if (snapshot.Statistics is { } statistics)
        {
            foreach (var (cityName, draws) in statistics.DestinationDraws)
                engine.Statistics.DestinationDraws[cityName] = draws;
            foreach (var (railroadIndex, fees) in statistics.RailroadFeesCollected)
                engine.Statistics.RailroadFeesCollected[railroadIndex] = fees;
            foreach (var round in statistics.NetWorth)
                engine.Statistics.NetWorthByRound[round.Round] = round.Values.ToList();
        }

        if (snapshot.Turn.PlannedRoute is { } plannedRoute && snapshot.Turn.PlannedRouteKey is { } plannedRouteKey)
        {
            var segments = plannedRoute.Segments.Select(segment => new RouteSegment
            {
                FromNodeId = segment.FromNodeId,
                ToNodeId = segment.ToNodeId,
                RailroadIndex = segment.RailroadIndex
            }).ToList();
            engine._plannedMove = new PlannedMove(plannedRouteKey, new Route(plannedRoute.NodeIds, segments, plannedRoute.TotalCost), snapshot.Turn.PlannedRouteApproach);
        }

        return engine;
    }

    public static GameEngine FromSnapshot(GameState snapshot, MapDefinition mapDefinition, IRandomProvider randomProvider, int superchiefPrice = 40_000)
    {
        return FromSnapshot(snapshot, mapDefinition, randomProvider, GameSettings.Default with { SuperchiefPrice = superchiefPrice });
    }

    private static string SerializeSelectedRouteSegment(string fromNodeId, string toNodeId, int railroadIndex)
    {
        return string.Concat(fromNodeId, "|", toNodeId, "|", railroadIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public static int GetRailroadPurchasePrice(int railroadIndex)
    {
        if (railroadIndex == 0)
        {
            return RailroadPrices[0];
        }

        if (railroadIndex > 0 && railroadIndex <= RailroadPrices.Length)
        {
            return RailroadPrices[railroadIndex - 1];
        }

        return 10_000;
    }

    public static int GetUpgradeCost(LocomotiveType currentEngineType, LocomotiveType targetEngineType, GameSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return (currentEngineType, targetEngineType) switch
        {
            (LocomotiveType.Freight, LocomotiveType.Express) => settings.ExpressPrice,
            (LocomotiveType.Freight, LocomotiveType.Superchief) => settings.SuperchiefPrice,
            (LocomotiveType.Express, LocomotiveType.Superchief) => settings.SuperchiefPrice,
            _ => -1
        };
    }

    public static int GetUpgradeCost(LocomotiveType currentEngineType, LocomotiveType targetEngineType, int superchiefPrice)
    {
        return GetUpgradeCost(
            currentEngineType,
            targetEngineType,
            GameSettings.Default with { SuperchiefPrice = superchiefPrice });
    }

    public static int GetPublicFee(GameSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return settings.PublicFee;
    }

    public static int GetPrivateFee(GameSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return settings.PrivateFee;
    }

    /// <summary>
    /// Which friendly fees a turn that rode public railroads and/or the rider's own pays. Unless
    /// <see cref="GameSettings.ChargePublicAndOwnFeesSeparately"/> is on, riding both pays just the higher of the two.
    /// </summary>
    public static (bool UsesPublicFee, bool UsesPrivateFee) ResolveFriendlyFees(GameSettings settings, bool usesPublicFee, bool usesPrivateFee)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.ChargePublicAndOwnFeesSeparately || !usesPublicFee || !usesPrivateFee)
        {
            return (usesPublicFee, usesPrivateFee);
        }

        return settings.PrivateFee > settings.PublicFee ? (false, true) : (true, false);
    }

    public static int GetUnfriendlyFee(GameSettings settings, bool allRailroadsSold)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return allRailroadsSold ? settings.UnfriendlyFee2 : settings.UnfriendlyFee1;
    }

    /// <summary>
    /// The fee <paramref name="rider"/> owes this turn for riding an opponent's railroad, as the engine charges it:
    /// the owner's full rate, else the reduced rate it was ridden at, else the rider's established rate.
    /// </summary>
    public static int GetOpponentRailroadFeeThisTurn(GameSettings settings, GameState state, PlayerState? rider, int railroadIndex)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(state);

        if (state.Turn.RailroadsRequiringFullOwnerRateThisTurn.Contains(railroadIndex))
        {
            return GetUnfriendlyFee(settings, state.AllRailroadsSold);
        }

        return state.Turn.ReducedRailroadFeesThisTurn.FirstOrDefault(entry => entry.RailroadIndex == railroadIndex)?.FeeAmount
            ?? rider?.GrandfatheredRailroadFees.FirstOrDefault(entry => entry.RailroadIndex == railroadIndex)?.FeeAmount
            ?? GetPrivateFee(settings);
    }

    #endregion

    #region Private Helpers

    private void EnsureInProgress()
    {
        if (GameStatus != GameStatus.InProgress)
            throw new InvalidOperationException("Game is not in progress.");
    }

    private CityDefinition DrawRandomCity()
    {
        var regionsWithProb = MapDefinition.Regions
            .Where(r => r.Probability.HasValue && r.Probability.Value > 0)
            .ToList();

        if (regionsWithProb.Count == 0)
        {
            // Fallback: pick any city
            return MapDefinition.Cities[_randomProvider.RollDiceIndividual(1)[0] % MapDefinition.Cities.Count];
        }

        var regionProbs = regionsWithProb.Select(r => r.Probability!.Value).ToList();
        int regionIdx = _randomProvider.WeightedDraw(regionProbs);
        var selectedRegion = regionsWithProb[regionIdx];

        var citiesInRegion = MapDefinition.Cities
            .Where(c => c.RegionCode == selectedRegion.Code && c.Probability.HasValue && c.Probability.Value > 0)
            .ToList();

        if (citiesInRegion.Count == 0)
        {
            // Fallback to all cities in the region
            citiesInRegion = MapDefinition.Cities.Where(c => c.RegionCode == selectedRegion.Code).ToList();
            if (citiesInRegion.Count == 0)
                return MapDefinition.Cities[0]; // Ultimate fallback
            return citiesInRegion[_randomProvider.RollDiceIndividual(1)[0] % citiesInRegion.Count];
        }

        var cityProbs = citiesInRegion.Select(c => c.Probability!.Value).ToList();
        int cityIdx = _randomProvider.WeightedDraw(cityProbs);
        return citiesInRegion[cityIdx];
    }

    private CityDefinition DrawRandomCityFromRegion(string regionCode)
    {
        var citiesInRegion = MapDefinition.Cities
            .Where(city => string.Equals(city.RegionCode, regionCode, StringComparison.OrdinalIgnoreCase)
                && city.Probability.HasValue
                && city.Probability.Value > 0)
            .ToList();

        if (citiesInRegion.Count == 0)
        {
            throw new InvalidOperationException($"Region '{regionCode}' has no weighted destination city candidates.");
        }

        var cityProbabilities = citiesInRegion.Select(city => city.Probability!.Value).ToList();
        var cityIndex = _randomProvider.WeightedDraw(cityProbabilities);
        return citiesInRegion[cityIndex];
    }

    private PendingRegionChoice? BuildPendingRegionChoice(Player player, string triggeredRegionCode, PendingDestinationAssignmentKind assignmentKind)
    {
        var currentRegionCode = player.CurrentCity.RegionCode;
        var eligibleRegions = MapDefinition.Regions
            .Select(region => new
            {
                region.Code,
                EligibleCityCount = MapDefinition.Cities.Count(city => string.Equals(city.RegionCode, region.Code, StringComparison.OrdinalIgnoreCase)
                    && city.Probability.HasValue
                    && city.Probability.Value > 0)
            })
            .Where(region => region.EligibleCityCount > 0)
            .ToList();

        if (eligibleRegions.Count == 0)
        {
            return null;
        }

        return new PendingRegionChoice
        {
            PlayerIndex = player.Index,
            CurrentCityName = player.CurrentCity.Name,
            CurrentRegionCode = currentRegionCode,
            TriggeredByInitialRegionCode = triggeredRegionCode,
            AssignmentKind = assignmentKind,
            EligibleRegionCodes = eligibleRegions.Select(region => region.Code).ToList(),
            EligibleCityCountsByRegion = eligibleRegions.ToDictionary(
                region => region.Code,
                region => region.EligibleCityCount,
                StringComparer.OrdinalIgnoreCase)
        };
    }

    private void FinalizeDestinationAssignment(Player player, CityDefinition city, PendingDestinationAssignmentKind assignmentKind)
    {
        if (assignmentKind == PendingDestinationAssignmentKind.DeclaredAlternateDestination)
        {
            FinalizeDeclaredAlternateDestinationAssignment(player, city);
            return;
        }

        if (string.Equals(city.RegionCode, player.CurrentCity.RegionCode, StringComparison.OrdinalIgnoreCase)
            && string.Equals(city.Name, player.CurrentCity.Name, StringComparison.OrdinalIgnoreCase))
        {
            player.Destination = null;
            player.TripOriginCity = null;
            CurrentTurn.Phase = TurnPhase.EndTurn;
            return;
        }

        player.Destination = city;
        player.TripOriginCity = player.CurrentCity;
        player.ActiveRoute = null;
        player.RouteProgressIndex = 0;
        player.UsedSegments.Clear();
        CountDestinationDraw(city);
        DestinationAssigned?.Invoke(this, new DestinationAssignedEventArgs(player, city));

        if (_settings.HomeSwapping && !player.HasResolvedHomeSwap)
        {
            CurrentTurn.PendingHomeSwap = new PendingHomeSwap
            {
                PlayerIndex = player.Index,
                CurrentHomeCityName = player.HomeCity.Name,
                FirstDestinationCityName = city.Name
            };
            CurrentTurn.Phase = TurnPhase.HomeSwap;
            return;
        }

        CurrentTurn.Phase = HasPreparedBonusMove()
            ? TurnPhase.Move
            : TurnPhase.Roll;
    }

    private void HandleArrival(Player player, int actualSteps)
    {
        var diceResult = CurrentTurn.DiceResult;
        var whiteDiceTotal = diceResult?.WhiteDice.Sum() ?? 0;
        var hasUnusedSuperchiefRedDie = player.LocomotiveType == LocomotiveType.Superchief
            && diceResult?.RedDie is int
            && actualSteps <= whiteDiceTotal;
        var pendingFees = CalculatePendingFeeAmount(player);

        CurrentTurn.BonusRollAvailable = CurrentTurn.BonusRollAvailable || hasUnusedSuperchiefRedDie;

        // Calculate payout
        int payout = 0;
        var tripOriginCity = player.TripOriginCity ?? player.CurrentCity;
        var arrivingHomeWhileDeclared = player.HasDeclared
            && string.Equals(player.Destination?.Name, player.HomeCity.Name, StringComparison.OrdinalIgnoreCase);
        var shouldAwardPayout = !arrivingHomeWhileDeclared
            || string.Equals(player.AlternateDestination?.Name, player.HomeCity.Name, StringComparison.OrdinalIgnoreCase);
        if (shouldAwardPayout
            && player.Destination != null
            && tripOriginCity.PayoutIndex.HasValue
            && player.Destination.PayoutIndex.HasValue)
        {
            var originPayoutIndex = tripOriginCity.PayoutIndex.Value;
            var destinationPayoutIndex = player.Destination.PayoutIndex.Value;
            if (!MapDefinition.TryGetPayout(originPayoutIndex, destinationPayoutIndex, out payout))
            {
                throw new InvalidOperationException(
                    $"Map payout chart does not define a payout from '{tripOriginCity.Name}' ({originPayoutIndex}) to '{player.Destination.Name}' ({destinationPayoutIndex}).");
            }
        }

        player.Cash += payout;

        var destination = player.Destination!;
        CurrentTurn.ArrivalResolution = new ArrivalResolution
        {
            PlayerIndex = player.Index,
            DestinationCityName = destination.Name,
            PayoutAmount = payout,
            CashAfterPayout = player.Cash,
            PurchaseOpportunityAvailable = !arrivingHomeWhileDeclared,
            Message = arrivingHomeWhileDeclared
                ? $"{player.Name} reached home, collected ${payout:N0}, and has ${pendingFees:N0} in fees due before victory is confirmed."
                : $"{player.Name} reached {destination.Name}, collected ${payout:N0}, and has ${pendingFees:N0} in fees due."
        };
        player.Destination = null;
        player.ActiveRoute = null;
        player.UsedSegments.Clear();

        DestinationReached?.Invoke(this, new DestinationReachedEventArgs(player, destination, payout, player.Cash, purchaseOpportunityAvailable: !arrivingHomeWhileDeclared));

        // Arriving home never wins by itself: a player wins by declaring at home, which they can do only when it is
        // their turn to draw a destination (next turn, or this one after a bonus out). Others can win first.
        if (arrivingHomeWhileDeclared)
        {
            CurrentTurn.Phase = TurnPhase.UseFees;
            ResolveUseFees();
            return;
        }

        player.TripOriginCity = null;
        CurrentTurn.Phase = TurnPhase.Purchase;
    }

    private void ContinueAfterPurchase(Player player)
    {
        if (CurrentTurn.BonusRollAvailable)
        {
            PrepareBonusMove(player);

            if (player.Destination is null)
            {
                CurrentTurn.Phase = TurnPhase.DrawDestination;
                return;
            }

            CurrentTurn.Phase = TurnPhase.Move;
            return;
        }

        CurrentTurn.Phase = TurnPhase.UseFees;
        ResolveUseFees();
    }

    private void StartBonusMove(Player player)
    {
        PrepareBonusMove(player);
        CurrentTurn.Phase = TurnPhase.Move;
    }

    private void PrepareBonusMove(Player player)
    {
        int bonusMovement;

        if (player.LocomotiveType == LocomotiveType.Superchief
            && CurrentTurn.DiceResult?.RedDie is int preservedRedDie
            && (CurrentTurn.DiceResult.WhiteDice?.Sum() ?? 0) > 0)
        {
            bonusMovement = preservedRedDie;
        }
        else
        {
            bonusMovement = _randomProvider.RollDiceIndividual(1)[0];
        }

        CurrentTurn.DiceResult = new DiceResult([0, 0], bonusMovement);
        CurrentTurn.MovementAllowance = bonusMovement;
        CurrentTurn.MovementRemaining = bonusMovement;
        CurrentTurn.BonusRollAvailable = false;
        CurrentTurn.ArrivalResolution = null;
    }

    private bool HasPreparedBonusMove()
    {
        return CurrentTurn.DiceResult?.RedDie is int
            && CurrentTurn.WhiteDiceAreCleared()
            && CurrentTurn.MovementAllowance > 0
            && CurrentTurn.MovementRemaining >= 0;
    }

    private void ResolveUseFees()
    {
        var player = CurrentTurn.ActivePlayer;
        var feeCalculation = BuildFeeCalculation(player, CurrentTurn.RailroadsRiddenThisTurn);
        var pendingFeeAmount = CalculatePendingFeeAmount(player);
        CurrentTurn.PendingFeeAmount = pendingFeeAmount;

        if (!feeCalculation.HasCharges || pendingFeeAmount <= 0)
        {
            ResolvePostFeeState(player);
            ClearForcedSaleContext();
            CurrentTurn.Phase = TurnPhase.EndTurn;
            return;
        }

        if (player.Cash < pendingFeeAmount)
        {
            BeginForcedSale(player, pendingFeeAmount);
            return;
        }

        if (feeCalculation.UsesPublicFee)
        {
            var fee = GetPublicFee(_settings);
            player.Cash -= fee;
            player.TotalFeesPaid += fee;
            UsageFeeCharged?.Invoke(this, new UsageFeeChargedEventArgs(player, null, fee, []));
        }

        if (feeCalculation.UsesPrivateFee)
        {
            var fee = GetPrivateFee(_settings);
            player.Cash -= fee;
            player.TotalFeesPaid += fee;
            UsageFeeCharged?.Invoke(this, new UsageFeeChargedEventArgs(player, null, fee, []));
        }

        foreach (var feeBucket in feeCalculation.OpponentBuckets.Values.OrderBy(bucket => bucket.Owner?.Index ?? -1))
        {
            var fee = feeBucket.FeeAmount;

            player.Cash -= fee;
            player.TotalFeesPaid += fee;
            if (feeBucket.Owner is not null)
            {
                feeBucket.Owner.Cash += fee;
                feeBucket.Owner.TotalFeesCollected += fee;
                player.FeesPaidToPlayers[feeBucket.Owner.Index] = player.FeesPaidToPlayers.GetValueOrDefault(feeBucket.Owner.Index) + fee;
                CreditRailroadFees(feeBucket);
            }

            UsageFeeCharged?.Invoke(this, new UsageFeeChargedEventArgs(player, feeBucket.Owner, fee, feeBucket.Railroads));
        }

        ResolvePostFeeState(player);
        ClearForcedSaleContext();
        CurrentTurn.Phase = TurnPhase.EndTurn;
    }

    /// <summary>
    /// A player at home wins only with the winning cash left after paying this turn's fees. When they have it, the
    /// fees are paid and the game ends; otherwise nothing changes and the turn goes on (fees are paid at its end).
    /// </summary>
    /// <summary>The fees the active player has run up so far this turn, paid when it ends.</summary>
    public int ActivePlayerFeesOwedThisTurn => CalculatePendingFeeAmount(CurrentTurn.ActivePlayer);

    private bool TryWinAtHomeAfterFees(Player player)
    {
        var pendingFees = CalculatePendingFeeAmount(player);
        if (player.Cash - pendingFees < _settings.WinningCash)
        {
            return false;
        }

        if (pendingFees > 0)
        {
            CurrentTurn.Phase = TurnPhase.UseFees;
            ResolveUseFees();
        }

        player.TripOriginCity = null;
        Winner = player;
        GameStatus = GameStatus.Completed;
        GameOver?.Invoke(this, new GameOverEventArgs(player));
        return true;
    }

    private void ResolvePostFeeState(Player player)
    {
        if (player.HasDeclared && player.Cash < _settings.WinningCash)
        {
            UndeclarePlayer(player, payRoverFeeTo: null);
            return;
        }

        if (player.HasDeclared
            && string.Equals(player.CurrentCity.Name, player.HomeCity.Name, StringComparison.OrdinalIgnoreCase)
            && player.Cash >= _settings.WinningCash)
        {
            player.TripOriginCity = null;
            Winner = player;
            GameStatus = GameStatus.Completed;
            GameOver?.Invoke(this, new GameOverEventArgs(player));
        }
    }

    private void PrepareTurnForActivePlayer(Player player)
    {
        CurrentTurn.PendingRegionChoice = null;
        CurrentTurn.PendingHomeCityChoice = null;
        CurrentTurn.PendingHomeSwap = null;

        if (player.PendingImmediateArrival && player.Destination is not null)
        {
            player.PendingImmediateArrival = false;
            HandleArrival(player, 0);
            return;
        }

        if (_settings.HomeCityChoice && !player.HasResolvedHomeCityChoice)
        {
            CurrentTurn.PendingHomeCityChoice = BuildPendingHomeCityChoice(player);
            if (CurrentTurn.PendingHomeCityChoice is null)
            {
                player.HasResolvedHomeCityChoice = true;
                CurrentTurn.Phase = player.Destination is not null
                    ? TurnPhase.Roll
                    : TurnPhase.DrawDestination;
                return;
            }

            CurrentTurn.Phase = TurnPhase.HomeCityChoice;
            return;
        }

        CurrentTurn.Phase = player.Destination != null
            ? TurnPhase.Roll
            : TurnPhase.DrawDestination;
    }

    private PendingHomeCityChoice? BuildPendingHomeCityChoice(Player player)
    {
        var regionCode = player.HomeCity.RegionCode;
        var regionName = MapDefinition.Regions.FirstOrDefault(region => string.Equals(region.Code, regionCode, StringComparison.OrdinalIgnoreCase))?.Name
            ?? regionCode;
        // Only homes players have chosen are taken. The ones drawn for players still to choose are just where they
        // start, so the first to choose can have any city in the region (issue #201); a later player whose drawn home
        // was taken that way chooses another.
        var claimedHomeCities = Players
            .Where(otherPlayer => otherPlayer != player && otherPlayer.HasResolvedHomeCityChoice)
            .Select(otherPlayer => otherPlayer.HomeCity.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var eligibleCityNames = MapDefinition.Cities
            .Where(city => string.Equals(city.RegionCode, regionCode, StringComparison.OrdinalIgnoreCase))
            .Select(city => city.Name)
            .Where(cityName => !claimedHomeCities.Contains(cityName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(cityName => cityName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return eligibleCityNames.Count == 0
            ? null
            : new PendingHomeCityChoice
            {
                PlayerIndex = player.Index,
                RegionCode = regionCode,
                RegionName = regionName,
                CurrentHomeCityName = player.HomeCity.Name,
                EligibleCityNames = eligibleCityNames
            };
    }

    private void FinalizeDeclaredAlternateDestinationAssignment(Player player, CityDefinition city)
    {
        player.AlternateDestination = city;
        player.Destination = player.HomeCity;
        player.ActiveRoute = null;
        player.RouteProgressIndex = 0;
        CountDestinationDraw(city);

        DestinationAssigned?.Invoke(this, new DestinationAssignedEventArgs(player, city));

        CurrentTurn.Phase = string.Equals(city.Name, player.CurrentCity.Name, StringComparison.OrdinalIgnoreCase)
            ? TurnPhase.EndTurn
            : HasPreparedBonusMove()
                ? TurnPhase.Move
                : TurnPhase.Roll;
    }

    private void TryResolveRovers(Player movingPlayer, List<string> traversedNodeIds)
    {
        if (traversedNodeIds.Count == 0)
        {
            return;
        }

        var traversedNodeSet = traversedNodeIds
            .Where(nodeId => !string.IsNullOrWhiteSpace(nodeId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var declaredPlayer in Players.Where(candidate =>
                     candidate != movingPlayer
                     && candidate.HasDeclared
                     && !string.IsNullOrWhiteSpace(candidate.CurrentNodeId)
                     && traversedNodeSet.Contains(candidate.CurrentNodeId!)))
        {
            UndeclarePlayer(declaredPlayer, movingPlayer);
        }
    }

    private void UndeclarePlayer(Player player, Player? payRoverFeeTo)
    {
        if (!player.HasDeclared)
        {
            return;
        }

        player.HasDeclared = false;

        if (payRoverFeeTo is not null)
        {
            player.Cash -= _settings.RoverCash;
            payRoverFeeTo.Cash += _settings.RoverCash;
        }

        player.Destination = player.AlternateDestination;
        player.AlternateDestination = null;
        player.ActiveRoute = null;
        player.RouteProgressIndex = 0;

        if (player.Destination is not null
            && string.Equals(player.CurrentCity.Name, player.Destination.Name, StringComparison.OrdinalIgnoreCase))
        {
            player.PendingImmediateArrival = true;
        }
    }

    private void SetPlayerHomeCity(Player player, CityDefinition homeCity)
    {
        player.HomeCity = homeCity;
        player.CurrentCity = homeCity;
        player.CurrentNodeId = FindCityNodeId(homeCity)
            ?? throw new InvalidOperationException($"Unable to resolve a node for home city '{homeCity.Name}'.");
    }

    private void BeginForcedSale(Player player, int amountOwed)
    {
        CurrentTurn.PendingFeeAmount = amountOwed;

        if (player.OwnedRailroads.Count == 0)
        {
            EliminatePlayerForUnpaidFees(player, amountOwed, player.Cash, salesCompletedCount: 0);
            return;
        }

        CurrentTurn.ForcedSaleState = new ForcedSaleState
        {
            AmountOwed = amountOwed,
            CashBeforeFees = player.Cash,
            CashAfterLastSale = player.Cash,
            SalesCompletedCount = 0,
            CanPayNow = false,
            EliminationTriggered = false
        };
        CurrentTurn.AuctionState = null;
        CurrentTurn.SelectedRailroadForSaleIndex = player.OwnedRailroads
            .OrderBy(ownedRailroad => ownedRailroad.Name, StringComparer.OrdinalIgnoreCase)
            .Select(ownedRailroad => (int?)ownedRailroad.Index)
            .FirstOrDefault();
        CurrentTurn.Phase = TurnPhase.UseFees;
    }

    private void EliminatePlayerForUnpaidFees(Player player, int amountOwed, int cashBeforeFees, int salesCompletedCount)
    {
        CurrentTurn.ForcedSaleState = new ForcedSaleState
        {
            AmountOwed = amountOwed,
            CashBeforeFees = cashBeforeFees,
            CashAfterLastSale = player.Cash,
            SalesCompletedCount = salesCompletedCount,
            CanPayNow = false,
            EliminationTriggered = true
        };
        CurrentTurn.AuctionState = null;
        CurrentTurn.SelectedRailroadForSaleIndex = null;
        HandleBankruptcy(player);
        CurrentTurn.Phase = TurnPhase.EndTurn;
    }

    private void HandleBankruptcy(Player player)
    {
        if (player.OwnedRailroads.Count == 0)
        {
            player.IsBankrupt = true;
            player.IsActive = false;
            ClearTrip(player);
            PlayerBankrupt?.Invoke(this, new PlayerBankruptEventArgs(player));

            // Check if only one player remains
            var activePlayers = Players.Where(p => p.IsActive).ToList();
            if (activePlayers.Count == 1)
            {
                Winner = activePlayers[0];
                GameStatus = GameStatus.Completed;
                GameOver?.Invoke(this, new GameOverEventArgs(activePlayers[0]));
            }
        }
    }

    /// <summary>A bankrupt player leaves the board: no position, trip, route or used track.</summary>
    private static void ClearTrip(Player player)
    {
        player.Destination = null;
        player.AlternateDestination = null;
        player.TripOriginCity = null;
        player.ActiveRoute = null;
        player.RouteProgressIndex = 0;
        player.CurrentNodeId = null;
        player.HasDeclared = false;
        player.PendingImmediateArrival = false;
        player.UsedSegments.Clear();
        player.GrandfatheredRailroadIndices.Clear();
        player.GrandfatheredRailroadFees.Clear();
    }

    private void ClearForcedSaleContext()
    {
        CurrentTurn.PendingFeeAmount = 0;
        CurrentTurn.SelectedRailroadForSaleIndex = null;
        CurrentTurn.ForcedSaleState = null;
        CurrentTurn.AuctionState = null;
    }

    private AuctionState RequireOpenAuctionState(Railroad railroad)
    {
        var auctionState = CurrentTurn.AuctionState
            ?? throw new InvalidOperationException("There is no active auction.");

        if (auctionState.Status != AuctionStatus.Open)
            throw new InvalidOperationException("The auction is no longer open.");

        if (auctionState.RailroadIndex != railroad.Index)
            throw new InvalidOperationException("This railroad is not the subject of the active auction.");

        return auctionState;
    }

    private static void RequireCurrentAuctionParticipant(AuctionState auctionState, Player player)
    {
        if (auctionState.CurrentBidderPlayerIndex != player.Index)
            throw new InvalidOperationException("It is not this player's turn in the auction.");

        var participant = auctionState.Participants.FirstOrDefault(entry => entry.PlayerIndex == player.Index)
            ?? throw new InvalidOperationException("The player is not participating in this auction.");

        if (participant.HasDroppedOut || !participant.IsEligible)
            throw new InvalidOperationException("The player is not eligible to act in this auction.");
    }

    private void EvaluateAuctionCompletion(Railroad railroad)
    {
        var auctionState = CurrentTurn.AuctionState;
        if (auctionState is null)
        {
            return;
        }

        var remainingParticipants = auctionState.Participants
            .Where(participant => participant.IsEligible && !participant.HasDroppedOut)
            .ToList();

        if (auctionState.LastBidderPlayerIndex is null)
        {
            if (remainingParticipants.Count == 0 || remainingParticipants.All(participant => participant.HasPassedThisRound))
            {
                CompleteAuctionWithBankFallback(railroad);
            }

            return;
        }

        var nonLeadingParticipants = remainingParticipants
            .Where(participant => participant.PlayerIndex != auctionState.LastBidderPlayerIndex.Value)
            .ToList();

        if (nonLeadingParticipants.Count == 0 || nonLeadingParticipants.All(participant => participant.HasPassedThisRound))
        {
            var winner = Players[auctionState.LastBidderPlayerIndex.Value];
            CompleteAuctionWithWinner(railroad, winner, auctionState.CurrentBid);
        }
    }

    private List<AuctionParticipant> UpdateAuctionParticipantAffordability(
        List<AuctionParticipant> participants,
        int requiredBid,
        int? leaderPlayerIndex)
    {
        return participants
            .Select(participant =>
            {
                var cashOnHand = Players[participant.PlayerIndex].Cash;
                var shouldMarkAutoDrop = !participant.HasDroppedOut
                    && participant.IsEligible
                    && participant.PlayerIndex != leaderPlayerIndex
                    && cashOnHand < requiredBid;

                return new AuctionParticipant
                {
                    PlayerIndex = participant.PlayerIndex,
                    PlayerName = participant.PlayerName,
                    CashOnHand = cashOnHand,
                    LastBidAmount = participant.LastBidAmount,
                    IsEligible = participant.IsEligible && !shouldMarkAutoDrop,
                    HasDroppedOut = participant.HasDroppedOut || shouldMarkAutoDrop,
                    HasPassedThisRound = participant.HasPassedThisRound || shouldMarkAutoDrop,
                    LastAction = shouldMarkAutoDrop ? AuctionParticipantAction.AutoDropOut : participant.LastAction
                };
            })
            .ToList();
    }

    private void CompleteAuctionWithWinner(Railroad railroad, Player winner, int winningBid)
    {
        CurrentTurn.AuctionState = CurrentTurn.AuctionState is null
            ? null
            : new AuctionState
            {
                RailroadIndex = CurrentTurn.AuctionState.RailroadIndex,
                RailroadName = CurrentTurn.AuctionState.RailroadName,
                SellerPlayerIndex = CurrentTurn.AuctionState.SellerPlayerIndex,
                SellerPlayerName = CurrentTurn.AuctionState.SellerPlayerName,
                StartingPrice = CurrentTurn.AuctionState.StartingPrice,
                CurrentBid = winningBid,
                LastBidderPlayerIndex = winner.Index,
                CurrentBidderPlayerIndex = null,
                RoundNumber = CurrentTurn.AuctionState.RoundNumber,
                ConsecutiveNoBidTurnCount = CurrentTurn.AuctionState.ConsecutiveNoBidTurnCount,
                Status = AuctionStatus.Awarded,
                Participants = CurrentTurn.AuctionState.Participants
            };

        ResolveAuction(railroad, winner, winningBid);
        CurrentTurn.AuctionState = null;

        if (CurrentTurn.Phase == TurnPhase.UseFees)
        {
            ResolveUseFees();
        }
    }

    private void CompleteAuctionWithBankFallback(Railroad railroad)
    {
        CurrentTurn.AuctionState = CurrentTurn.AuctionState is null
            ? null
            : new AuctionState
            {
                RailroadIndex = CurrentTurn.AuctionState.RailroadIndex,
                RailroadName = CurrentTurn.AuctionState.RailroadName,
                SellerPlayerIndex = CurrentTurn.AuctionState.SellerPlayerIndex,
                SellerPlayerName = CurrentTurn.AuctionState.SellerPlayerName,
                StartingPrice = CurrentTurn.AuctionState.StartingPrice,
                CurrentBid = 0,
                LastBidderPlayerIndex = null,
                CurrentBidderPlayerIndex = null,
                RoundNumber = CurrentTurn.AuctionState.RoundNumber,
                ConsecutiveNoBidTurnCount = CurrentTurn.AuctionState.ConsecutiveNoBidTurnCount,
                Status = AuctionStatus.BankFallback,
                Participants = CurrentTurn.AuctionState.Participants
            };

        if (CurrentTurn.Phase == TurnPhase.UseFees)
        {
            CurrentTurn.AuctionState = null;
            SellRailroadToBank(railroad);
            return;
        }

        ResolveAuction(railroad, winner: null, winningBid: 0);
        CurrentTurn.AuctionState = null;
    }

    private static int? GetNextOpenParticipantIndex(List<AuctionParticipant> participants, int currentPlayerIndex)
    {
        if (participants.Count == 0)
        {
            return null;
        }

        var currentPosition = participants
            .Select((participant, index) => new { participant, index })
            .Where(entry => entry.participant.PlayerIndex == currentPlayerIndex)
            .Select(entry => entry.index)
            .DefaultIfEmpty(-1)
            .First();

        if (currentPosition < 0)
        {
            return participants.FirstOrDefault(participant => participant.IsEligible && !participant.HasDroppedOut)?.PlayerIndex;
        }

        for (var offset = 1; offset <= participants.Count; offset++)
        {
            var candidate = participants[(currentPosition + offset) % participants.Count];
            if (candidate.IsEligible && !candidate.HasDroppedOut)
            {
                return candidate.PlayerIndex;
            }
        }

        return null;
    }

    private void CheckAllRailroadsSold()
    {
        var allRailroadsSold = Railroads.Where(r => !r.IsPublic).All(r => r.Owner != null);
        if (!AllRailroadsSold && allRailroadsSold)
        {
            var preSaleFee = GetUnfriendlyFee(_settings, allRailroadsSold: false);
            GrandfatherPlayersOnOpponentRailroads(preSaleFee);

            // Railroads the active player already rode this turn were ridden before the sale, so they keep that rate.
            foreach (var railroadIndex in CurrentTurn.RailroadsRequiringFullOwnerRateThisTurn)
            {
                RecordReducedRailroadFee(railroadIndex, preSaleFee);
            }

            CurrentTurn.RailroadsRequiringFullOwnerRateThisTurn.Clear();
        }

        AllRailroadsSold = allRailroadsSold;
    }

    private int CalculatePendingFeeAmount(Player player)
    {
        return CalculateFeeAmount(player, CurrentTurn.RailroadsRiddenThisTurn);
    }

    /// <summary>This turn's fees for riding the given railroads.</summary>
    private int CalculateFeeAmount(Player player, IEnumerable<int> railroadIndices)
    {
        var feeCalculation = BuildFeeCalculation(player, railroadIndices);
        if (!feeCalculation.HasCharges)
        {
            return 0;
        }

        var amount = 0;

        if (feeCalculation.UsesPublicFee)
        {
            amount += GetPublicFee(_settings);
        }

        if (feeCalculation.UsesPrivateFee)
        {
            amount += GetPrivateFee(_settings);
        }

        amount += feeCalculation.OpponentBuckets.Values.Sum(feeBucket => feeBucket.FeeAmount);

        return amount;
    }

    private FeeCalculation BuildFeeCalculation(Player rider, IEnumerable<int> railroadIndices)
    {
        var opponentBuckets = new Dictionary<int, FeeBucket>();
        var usesPublicFee = false;
        var usesPrivateFee = false;

        foreach (var rrIdx in railroadIndices)
        {
            var railroad = Railroads.FirstOrDefault(r => r.Index == rrIdx);
            if (railroad == null)
            {
                continue;
            }

            if (railroad.Owner is null)
            {
                usesPublicFee = true;
                continue;
            }

            if (railroad.Owner == rider)
            {
                usesPrivateFee = true;
                continue;
            }

            var feeAmount = CurrentTurn.RailroadsRequiringFullOwnerRateThisTurn.Contains(railroad.Index)
                ? GetUnfriendlyFee(_settings, AllRailroadsSold)
                : CurrentTurn.ReducedRailroadFeesThisTurn.TryGetValue(railroad.Index, out var reducedFee)
                    ? reducedFee
                    : rider.GrandfatheredRailroadFees.TryGetValue(railroad.Index, out var grandfatheredFee)
                        ? grandfatheredFee
                        : GetPrivateFee(_settings);

            AddRailroadToFeeBucket(opponentBuckets, railroad, feeAmount);
        }

        (usesPublicFee, usesPrivateFee) = ResolveFriendlyFees(_settings, usesPublicFee, usesPrivateFee);
        return new FeeCalculation(usesPublicFee, usesPrivateFee, opponentBuckets);
    }

    private static void UpdateGrandfatheredRailroadAccess(Player player, int railroadIndex)
    {
        if (player.GrandfatheredRailroadIndices.Count == 0)
        {
            return;
        }

        if (player.GrandfatheredRailroadIndices.Contains(railroadIndex))
        {
            player.GrandfatheredRailroadIndices.IntersectWith([railroadIndex]);
            foreach (var grandfatheredRailroad in player.GrandfatheredRailroadFees.Keys.Where(index => index != railroadIndex).ToList())
            {
                player.GrandfatheredRailroadFees.Remove(grandfatheredRailroad);
            }
            return;
        }

        player.GrandfatheredRailroadIndices.Clear();
        player.GrandfatheredRailroadFees.Clear();
    }

    private void TrackRailroadFeeRate(Player rider, int railroadIndex)
    {
        var railroad = Railroads.FirstOrDefault(candidate => candidate.Index == railroadIndex);
        if (railroad is null || railroad.Owner is null || railroad.Owner == rider)
        {
            return;
        }

        if (rider.GrandfatheredRailroadFees.TryGetValue(railroadIndex, out var grandfatheredFee))
        {
            // Leaving the railroad later ends the established rate, not what this ride costs.
            RecordReducedRailroadFee(railroadIndex, grandfatheredFee);
        }
        else if (!rider.GrandfatheredRailroadIndices.Contains(railroadIndex))
        {
            CurrentTurn.RailroadsRequiringFullOwnerRateThisTurn.Add(railroadIndex);
        }
    }

    private void RecordReducedRailroadFee(int railroadIndex, int feeAmount)
    {
        CurrentTurn.ReducedRailroadFeesThisTurn[railroadIndex] = Math.Max(
            feeAmount,
            CurrentTurn.ReducedRailroadFeesThisTurn.GetValueOrDefault(railroadIndex));
    }

    private void UpdateGrandfatheringForOwnershipChange(int railroadIndex, Player? previousOwner, Player? newOwner)
    {
        foreach (var rider in Players)
        {
            rider.GrandfatheredRailroadIndices.Remove(railroadIndex);
            rider.GrandfatheredRailroadFees.Remove(railroadIndex);
        }

        if (newOwner is null)
        {
            return;
        }

        // Each rider keeps the rate they rode it at: the public fee on an unowned railroad, their own railroad's fee for
        // the seller (issue #200: selling the railroad they're on mustn't cost them the opponent's rate to get off it),
        // and the opponent's fee for anyone else.
        foreach (var rider in Players.Where(player => player != newOwner && IsPlayerOnRailroadNode(player, railroadIndex)))
        {
            var preservedFee = previousOwner is null ? GetPublicFee(_settings)
                : previousOwner == rider ? GetPrivateFee(_settings)
                : GetUnfriendlyFee(_settings, AllRailroadsSold);
            GrantGrandfatheredAccess(rider, railroadIndex, preservedFee);
        }
    }

    private void GrandfatherPlayersOnOpponentRailroads(int preservedFee)
    {
        foreach (var rider in Players.Where(player => !string.IsNullOrWhiteSpace(player.CurrentNodeId)))
        {
            foreach (var railroad in Railroads.Where(railroad =>
                         railroad.Owner is not null
                         && railroad.Owner != rider
                         && IsPlayerOnRailroadNode(rider, railroad.Index)
                         && !rider.GrandfatheredRailroadIndices.Contains(railroad.Index)))
            {
                GrantGrandfatheredAccess(rider, railroad.Index, preservedFee);
            }
        }
    }

    private static void GrantGrandfatheredAccess(Player rider, int railroadIndex, int feeAmount)
    {
        rider.GrandfatheredRailroadIndices.Add(railroadIndex);
        rider.GrandfatheredRailroadFees[railroadIndex] = feeAmount;
    }

    private bool IsPlayerOnRailroadNode(Player player, int railroadIndex)
    {
        if (string.IsNullOrWhiteSpace(player.CurrentNodeId))
        {
            return false;
        }

        return MapDefinition.RailroadRouteSegments.Any(segment =>
            segment.RailroadIndex == railroadIndex
            && (string.Equals(NodeKey(segment.StartRegionIndex, segment.StartDotIndex), player.CurrentNodeId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(NodeKey(segment.EndRegionIndex, segment.EndDotIndex), player.CurrentNodeId, StringComparison.OrdinalIgnoreCase)));
    }

    private static void AddRailroadToFeeBucket(
        Dictionary<int, FeeBucket> feeBuckets,
        Railroad railroad,
        int feeAmount)
    {
        var ownerKey = railroad.Owner!.Index;
        if (!feeBuckets.TryGetValue(ownerKey, out var bucket))
        {
            bucket = new FeeBucket(railroad.Owner, feeAmount);
            feeBuckets[ownerKey] = bucket;
        }

        bucket.Railroads.Add(railroad.Index);
        bucket.RailroadRates[railroad.Index] = feeAmount;
        if (feeAmount > bucket.FeeAmount)
        {
            bucket.FeeAmount = feeAmount;
        }
    }

    /// <summary>
    /// The fee group riding <paramref name="railroad"/> pays into. Public and own railroads share one group unless
    /// <see cref="GameSettings.ChargePublicAndOwnFeesSeparately"/> is on.
    /// </summary>
    private int GetFeeGroup(Player player, Railroad railroad)
    {
        return railroad.Owner switch
        {
            null => RouteFeeGroups.Public,
            _ when railroad.Owner == player => _settings.ChargePublicAndOwnFeesSeparately ? RouteFeeGroups.Private : RouteFeeGroups.Public,
            _ => RouteFeeGroups.ForOpponent(railroad.Owner.Index)
        };
    }

    private int GetTraversalFee(Player player, Railroad railroad)
    {
        return player.GrandfatheredRailroadFees.TryGetValue(railroad.Index, out var grandfatheredFee)
               && railroad.Owner is not null
               && railroad.Owner != player
            ? grandfatheredFee
            : GetFullTraversalFee(player, railroad);
    }

    private int GetFullTraversalFee(Player player, Railroad railroad)
    {
        return railroad.Owner switch
        {
            null => GetPublicFee(_settings),
            _ when railroad.Owner == player => GetPrivateFee(_settings),
            _ => GetUnfriendlyFee(_settings, AllRailroadsSold)
        };
    }

    /// <summary>
    /// Whether riding <paramref name="railroadIndex"/> on from <paramref name="state"/> still costs its grandfathered
    /// rate. As <see cref="UpdateGrandfatheredRailroadAccess"/> plays it, the rate lasts only while the player rides
    /// nothing but that railroad: once a route leaves it, coming back costs the owner's full rate.
    /// </summary>
    private static bool IsGrandfatheredFrom(Player player, RoutePlanningState state, int railroadIndex)
    {
        return player.GrandfatheredRailroadFees.ContainsKey(railroadIndex)
            && (state.LastRailroadIndex < 0 || (state.KeepsGrandfather && state.LastRailroadIndex == railroadIndex));
    }

    /// <summary>
    /// The railroads at the player's position they're established on, public (a sale while they ride it grandfathers
    /// them at the public rate) or already grandfathered, that run from there to <paramref name="destNodeId"/> on
    /// track not yet ridden this trip. Empty for a route that doesn't start where the player is.
    /// </summary>
    private HashSet<int> FindEstablishedRailroadsToDestination(Player player, string startNodeId, string destNodeId)
    {
        var established = new HashSet<int>();
        if (!string.Equals(startNodeId, player.CurrentNodeId, StringComparison.OrdinalIgnoreCase)
            || !_adjacency.TryGetValue(startNodeId, out var startEdges))
        {
            return established;
        }

        foreach (var railroadIndex in startEdges.Select(edge => edge.RailroadIndex).Distinct())
        {
            if (!RailroadsByIndex.TryGetValue(railroadIndex, out var railroad)
                || !(railroad.Owner is null || (railroad.Owner != player && player.GrandfatheredRailroadFees.ContainsKey(railroadIndex))))
            {
                continue;
            }

            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { startNodeId };
            var queue = new Queue<string>([startNodeId]);
            while (queue.TryDequeue(out var nodeId))
            {
                if (string.Equals(nodeId, destNodeId, StringComparison.OrdinalIgnoreCase))
                {
                    established.Add(railroadIndex);
                    break;
                }

                foreach (var edge in _adjacency.GetValueOrDefault(nodeId) ?? [])
                {
                    if (edge.RailroadIndex == railroadIndex && !edge.UsesAny(player.UsedSegments) && visited.Add(edge.ToNodeId))
                    {
                        queue.Enqueue(edge.ToNodeId);
                    }
                }
            }
        }

        return established;
    }

    /// <summary>An opponent's railroad the player pays the full rate for, riding it on from <paramref name="state"/>.</summary>
    private bool IsUnfriendlyRailroadFrom(Player player, RoutePlanningState state, int railroadIndex)
    {
        RailroadsByIndex.TryGetValue(railroadIndex, out var railroad);
        return railroad?.Owner is not null
            && railroad.Owner != player
            && !IsGrandfatheredFrom(player, state, railroadIndex);
    }

    /// <summary>The railroad <paramref name="state"/> arrived on is an opponent's that the player pays the full rate for.</summary>
    private bool ArrivedOnUnfriendlyRailroad(Player player, RoutePlanningState state)
    {
        return state.LastRailroadIndex >= 0
            && RailroadsByIndex.TryGetValue(state.LastRailroadIndex, out var railroad)
            && railroad.Owner is not null
            && railroad.Owner != player
            && !state.KeepsGrandfather;
    }

    /// <summary>
    /// The fee riding <paramref name="railroad"/> on from <paramref name="state"/> adds to the turn. Each fee group is
    /// paid once a turn at the highest rate ridden in it (see <see cref="CalculateFees"/>), so an owner already paid
    /// a grandfathered rate this turn is owed the difference when the route then rides them at the full rate.
    /// </summary>
    private RoutePlanningFeeStep PlanTraversalFee(Player player, Railroad railroad, RoutePlanningState state, bool startsNewTurnFees)
    {
        var grandfathered = railroad.Owner is not null
            && railroad.Owner != player
            && IsGrandfatheredFrom(player, state, railroad.Index);
        var feePerTurn = grandfathered
            ? player.GrandfatheredRailroadFees[railroad.Index]
            : GetFullTraversalFee(player, railroad);
        var feeGroupFlag = RouteFeeGroups.ToFlag(GetFeeGroup(player, railroad));
        var paidFeeGroups = startsNewTurnFees ? 0 : state.PaidFeeGroups;
        var reducedFeeGroup = startsNewTurnFees ? 0 : state.ReducedFeeGroup;
        var reducedFee = startsNewTurnFees ? 0 : state.ReducedFee;
        var feeAdded = 0;

        if ((paidFeeGroups & feeGroupFlag) == 0)
        {
            feeAdded = feePerTurn;
            if (grandfathered)
            {
                reducedFeeGroup = feeGroupFlag;
                reducedFee = feePerTurn;
            }
        }
        else if (reducedFeeGroup == feeGroupFlag && !grandfathered)
        {
            feeAdded = Math.Max(0, feePerTurn - reducedFee);
            reducedFeeGroup = 0;
            reducedFee = 0;
        }

        return new RoutePlanningFeeStep(feeAdded, feePerTurn, grandfathered, paidFeeGroups | feeGroupFlag, reducedFeeGroup, reducedFee);
    }

    private static RoutePlanningState NextPlanningState(string nodeId, int railroadIndex, int pointsLeft, RoutePlanningFeeStep fee)
    {
        return new RoutePlanningState(nodeId, railroadIndex, pointsLeft, fee.PaidFeeGroups, fee.ReducedFeeGroup, fee.ReducedFee, fee.Grandfathered);
    }

    private static int GetUpgradeCost(LocomotiveType from, LocomotiveType to)
    {
        return (from, to) switch
        {
            (LocomotiveType.Freight, LocomotiveType.Express) => 4000,
            (LocomotiveType.Freight, LocomotiveType.Superchief) => 20000,
            (LocomotiveType.Express, LocomotiveType.Superchief) => 20000,
            _ => -1 // Invalid upgrade
        };
    }

    private static string NodeKey(int regionIndex, int dotIndex) => $"{regionIndex}:{dotIndex}";

    private string? FindCityNodeId(CityDefinition city)
    {
        if (city.MapDotIndex.HasValue)
        {
            var region = MapDefinition.Regions.FirstOrDefault(r => r.Code == city.RegionCode);
            if (region != null)
            {
                return NodeKey(region.Index, city.MapDotIndex.Value);
            }
        }
        return null;
    }

    /// <summary>
    /// The route graph: an edge for each pip of movement (see <see cref="MovementLinks"/>), so a junction is never a
    /// stop. A player already standing on a junction can still ride away from it.
    /// </summary>
    private static Dictionary<string, List<RouteGraphEdge>> BuildAdjacency(MapDefinition mapDefinition)
    {
        var adjacency = new Dictionary<string, List<RouteGraphEdge>>(StringComparer.OrdinalIgnoreCase);
        void Add(MovementLink link)
        {
            if (!adjacency.TryGetValue(link.FromNodeId, out var edges))
            {
                edges = [];
                adjacency[link.FromNodeId] = edges;
            }

            edges.Add(new RouteGraphEdge(link));
        }

        var links = MovementLinks.Build(mapDefinition, out var junctionDepartures);
        foreach (var link in links)
        {
            Add(link);
            Add(link.Reversed());
        }

        foreach (var departure in junctionDepartures)
        {
            Add(departure);
        }

        return adjacency;
    }

    /// <summary>
    /// Whether a move can go straight from one stop to the next on a railroad, which may pass through a junction
    /// between them.
    /// </summary>
    public bool IsMovementStep(string fromNodeId, string toNodeId, int railroadIndex)
    {
        return _adjacency.TryGetValue(fromNodeId, out var edges)
            && edges.Any(edge => edge.RailroadIndex == railroadIndex
                && string.Equals(edge.ToNodeId, toNodeId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The track a route segment covers: the pieces of a railroad between its stops, which pass through any junction
    /// between them. Track is what a player can't ride twice on a trip.
    /// </summary>
    private IReadOnlyList<SegmentKey> TrackOf(string fromNodeId, string toNodeId, int railroadIndex)
    {
        return _adjacency.TryGetValue(fromNodeId, out var edges)
            && edges.FirstOrDefault(edge => edge.RailroadIndex == railroadIndex
                && string.Equals(edge.ToNodeId, toNodeId, StringComparison.OrdinalIgnoreCase)) is { } edge
                ? edge.Track
                : [new SegmentKey(fromNodeId, toNodeId, railroadIndex)];
    }

    /// <summary>
    /// The cheapest route, or the fee-priced shortest path when the search fails. A route that
    /// <paramref name="startsNextTurn"/> ignores this turn's roll and fees, also avoids
    /// <paramref name="extraUsedSegments"/>, and is null when the search fails. <paramref name="extraTurnWeight"/> is
    /// added to a route's weight for each turn it needs after the first, when arriving sooner is worth that much.
    /// With <paramref name="canRide"/>, the route keeps to the railroads it allows and is null when there's no such route.
    /// </summary>
    private Route? FindCheapestRoute(
        string startNodeId,
        string destNodeId,
        Player player,
        HashSet<SegmentKey>? extraUsedSegments = null,
        bool startsNextTurn = false,
        int extraTurnWeight = 0,
        Func<Railroad, bool>? canRide = null)
    {
        var routePlanningStopwatch = Stopwatch.StartNew();
        // Later turns move an average roll; the first turn moves what's left of this turn's roll (e.g. a bonus out), so
        // the planner knows which railroad the player will be sitting on, and paying for, when the next turn starts.
        var futureTurnMovementCapacity = GetAverageMovementPerTurn(player.LocomotiveType);
        var thisTurnIsKnown = !startsNextTurn && IsThisTurnsMovementKnown(player);
        var firstTurnMovementCapacity = thisTurnIsKnown ? CurrentTurn.MovementRemaining : futureTurnMovementCapacity;
        var cityCoverage = RoutePlanningCityCoverage;
        var estimatedStateCapacity = Math.Clamp(_adjacency.Count * 2, 256, 1024);
        var networkMetricsByPlayerIndex = new Dictionary<int, RoutePlanningNetworkMetrics>(Players.Count);
        var friendlyDestinationReachableNodes = BuildFriendlyReachableNodesForRoutePlanning(
            destNodeId,
            player,
            routePlanningStopwatch);
        // Fee groups the active player already owes this turn (e.g. the railroad they arrived on before moving on
        // with bonus movement). Riding them again before the turn ends costs nothing extra.
        var feeGroupsOwedThisTurn = startsNextTurn ? 0 : GetFeeGroupsOwedThisTurn(player);
        var opponentStrengths = BuildOpponentStrengths(player, cityCoverage, networkMetricsByPlayerIndex);
        // With this turn's roll known, how far each dot is from the destination, to tell when an opponent's railroad
        // already paid for this turn can carry the player all the way in.
        var dotsToDestination = thisTurnIsKnown ? CountDotsTo(destNodeId) : null;
        var frontRunnerPlayerIndex = FindFrontRunner(player, cityCoverage, networkMetricsByPlayerIndex);
        var establishedRailroads = FindEstablishedRailroadsToDestination(player, startNodeId, destNodeId);
        var startState = new RoutePlanningState(startNodeId, LastRailroadIndex: -1, PointsLeftInCurrentTurn: firstTurnMovementCapacity, PaidFeeGroups: feeGroupsOwedThisTurn);
        var priorityQueue = new PriorityQueue<RoutePlanningState, (int WeightedCost, int TotalCost, int TotalTurns, int TotalSegments)>(estimatedStateCapacity);
        var bestCosts = new Dictionary<RoutePlanningState, RoutePlanningCostKey>(estimatedStateCapacity)
        {
            [startState] = new RoutePlanningCostKey(0, 0, 0, 0)
        };
        var previous = new Dictionary<RoutePlanningState, RoutePlanningPrevious>(estimatedStateCapacity);
        var settledStates = new HashSet<RoutePlanningState>(estimatedStateCapacity);
        RoutePlanningDestinationChoice? bestDestination = null;

        priorityQueue.Enqueue(startState, (0, 0, 0, 0));

        while (priorityQueue.Count > 0)
        {
            if (routePlanningStopwatch.Elapsed >= RoutePlanningTimeLimit)
            {
                break;
            }

            var state = priorityQueue.Dequeue();
            if (!bestCosts.TryGetValue(state, out var stateCost) || !settledStates.Add(state))
            {
                continue;
            }

            if (bestDestination is not null && stateCost.WeightedCost > bestDestination.Value.CombinedWeightedCost)
            {
                break;
            }

            if (stateCost.TotalSegments >= RoutePlanningMaximumSegments)
            {
                continue;
            }

            if (string.Equals(state.NodeId, destNodeId, StringComparison.OrdinalIgnoreCase))
            {
                if (stateCost.TotalSegments > RoutePlanningMaximumSegments)
                {
                    continue;
                }

                var exitAnalysis = CalculateDestinationExitAnalysis(player, state, stateCost, futureTurnMovementCapacity, !startsNextTurn, routePlanningStopwatch);
                var tieBreakAnalysis = CalculateTieBreakAnalysis(player, startState, state, previous, opponentStrengths);
                var destinationChoice = new RoutePlanningDestinationChoice(state, stateCost, exitAnalysis, tieBreakAnalysis);
                if (bestDestination is null || IsBetterRouteDestination(destinationChoice, bestDestination.Value))
                {
                    bestDestination = destinationChoice;
                }

                continue;
            }

            if (!_adjacency.TryGetValue(state.NodeId, out var edges))
            {
                continue;
            }

            foreach (var edge in edges)
            {
                if (routePlanningStopwatch.Elapsed >= RoutePlanningTimeLimit)
                {
                    break;
                }

                if (edge.UsesAny(player.UsedSegments) || (extraUsedSegments is not null && edge.UsesAny(extraUsedSegments)))
                {
                    continue;
                }

                if (PathContainsTrack(previous, state, edge, routePlanningStopwatch))
                {
                    continue;
                }

                if (!RailroadsByIndex.TryGetValue(edge.RailroadIndex, out var railroad)
                    || (canRide is not null && !canRide(railroad)))
                {
                    continue;
                }

                var isFirstEdge = state.LastRailroadIndex < 0;
                var exhaustedTurnCapacity = !isFirstEdge && state.PointsLeftInCurrentTurn <= 0;
                var startsNewTurn = isFirstEdge || exhaustedTurnCapacity;
                var turnsAdded = startsNewTurn ? 1 : 0;
                // Each fee group (public, the player's own railroads, each opponent; see GetFeeGroup) is paid at most once per turn,
                // however often the route leaves and rejoins it.
                var feeGroupFlag = RouteFeeGroups.ToFlag(GetFeeGroup(player, railroad));
                var fee = PlanTraversalFee(player, railroad, state, startsNewTurnFees: exhaustedTurnCapacity);
                var additionalCost = fee.FeeAdded;
                var isUnfriendlySegment = railroad.Owner is not null && railroad.Owner != player && !fee.Grandfathered;
                var nextPointsLeft = (exhaustedTurnCapacity ? futureTurnMovementCapacity : state.PointsLeftInCurrentTurn) - 1;
                // Riding an opponent's railroad already paid for this turn, with the destination still within this
                // turn's roll, can't leave the player on it when the turn ends; getting off the destination is weighed
                // when it's reached. So it isn't held against the route, e.g. a bonus move riding the line it arrived on.
                var paidWayInThisTurn = isUnfriendlySegment
                    && additionalCost == 0
                    && stateCost.TotalTurns + turnsAdded == 1
                    && dotsToDestination is not null
                    && dotsToDestination.TryGetValue(edge.ToNodeId, out var dotsLeftToDestination)
                    && dotsLeftToDestination <= nextPointsLeft;
                var hostileExitPenalty = paidWayInThisTurn
                    ? 0
                    : CalculateHostileExitPenalty(player, state, edges, isUnfriendlySegment, friendlyDestinationReachableNodes);
                var frontRunnerSurcharge = additionalCost > 0 && railroad.Owner is not null && railroad.Owner.Index == frontRunnerPlayerIndex
                    ? RoutePlanningFrontRunnerFeeSurcharge
                    : 0;
                var weightedFee = CalculateRiskWeightedFee(
                    player,
                    state,
                    isUnfriendlySegment,
                    feeGroupFlag,
                    additionalCost,
                    fee.FeePerTurn,
                    turnNumber: stateCost.TotalTurns + turnsAdded,
                    startsNewTurn,
                    thisTurnIsKnown,
                    pointsUsedThisTurn: startsNewTurn ? 0 : (stateCost.TotalTurns <= 1 ? firstTurnMovementCapacity : futureTurnMovementCapacity) - state.PointsLeftInCurrentTurn,
                    futureTurnMovementCapacity);
                var staysEstablished = isFirstEdge
                    ? establishedRailroads.Contains(edge.RailroadIndex)
                    : state.StaysEstablished && edge.RailroadIndex == state.LastRailroadIndex;
                var leavesEstablished = establishedRailroads.Count > 0 && !staysEstablished && (isFirstEdge || state.StaysEstablished);
                var nextState = NextPlanningState(edge.ToNodeId, edge.RailroadIndex, nextPointsLeft, fee) with
                {
                    StaysEstablished = staysEstablished,
                    PointsLeftAfterOpponent = isUnfriendlySegment ? nextPointsLeft
                        : exhaustedTurnCapacity ? null
                        : state.PointsLeftAfterOpponent
                };
                var candidateCost = new RoutePlanningCostKey(
                    TotalCost: stateCost.TotalCost + additionalCost,
                    WeightedCost: stateCost.WeightedCost + weightedFee + RoutePlanningDirectnessPenaltyPerSegment + hostileExitPenalty + frontRunnerSurcharge
                        + (leavesEstablished ? RoutePlanningLeaveEstablishedPenalty : 0)
                        + (isUnfriendlySegment && !paidWayInThisTurn ? RoutePlanningUnfriendlyPenaltyPerSegment : 0)
                        + (exhaustedTurnCapacity ? extraTurnWeight : 0),
                    TotalTurns: stateCost.TotalTurns + turnsAdded,
                    TotalSegments: stateCost.TotalSegments + 1,
                    UnfriendlySegments: stateCost.UnfriendlySegments + (isUnfriendlySegment ? 1 : 0));

                if (candidateCost.TotalSegments > RoutePlanningMaximumSegments)
                {
                    continue;
                }

                if (bestCosts.TryGetValue(nextState, out var existingCost)
                    && !IsBetterRouteCost(candidateCost, existingCost))
                {
                    continue;
                }

                bestCosts[nextState] = candidateCost;
                previous[nextState] = new RoutePlanningPrevious(state, edge, additionalCost);
                priorityQueue.Enqueue(nextState, (candidateCost.WeightedCost, candidateCost.TotalCost, candidateCost.TotalTurns, candidateCost.TotalSegments));
            }
        }

        if (bestDestination is not null)
        {
            return BuildRouteFromPlanningResult(startState, bestDestination, previous);
        }

        // The fallback below can't keep to the railroads allowed.
        if (startsNextTurn || canRide is not null)
        {
            return null;
        }

        // Cheapest route failed (timed out, or every way in is too long): fall back to the shortest path, priced with
        // the same fee rules so it isn't reported as free.
        var fallbackRoute = FindShortestRoute(startNodeId, destNodeId, player);
        return fallbackRoute is null
            ? new Route([startState.NodeId], Array.Empty<RouteSegment>(), 0)
            : new Route(
                fallbackRoute.NodeIds,
                fallbackRoute.Segments,
                PriceRoute(fallbackRoute.Segments, player, feeGroupsOwedThisTurn, firstTurnMovementCapacity, futureTurnMovementCapacity));
    }

    /// <summary>
    /// The fee a dot adds when ranking routes. Turns after this one move an unknown roll, so a long stretch on one
    /// opponent's railroad may end a turn anywhere along it, and that owner is paid again the next turn. Pricing that
    /// stretch as if each turn moved exactly the average hides the risk: 11 dots of one opponent look like a single
    /// fee. Instead, each dot that carries on along the same opponent's track in those turns adds the chance a turn
    /// ends just before it times their fee. Getting back onto an opponent's railroad already paid for that turn, after
    /// riding other railroads (e.g. SOU, GM&amp;O, SOU), is priced the same way, with the chance the turn ends anywhere
    /// since the player got off it: otherwise weaving on and off one opponent looks like a single fee, though a short
    /// roll pays them again. This turn's roll is known, so its dots, and the fee where it ends, stay as priced.
    /// </summary>
    private int CalculateRiskWeightedFee(
        Player player,
        RoutePlanningState state,
        bool isUnfriendlySegment,
        int feeGroupFlag,
        int additionalCost,
        int feePerTurn,
        int turnNumber,
        bool startsNewTurn,
        bool thisTurnIsKnown,
        int pointsUsedThisTurn,
        int futureTurnMovementCapacity)
    {
        var continuesOpponentStretch = isUnfriendlySegment
            && RailroadsByIndex.TryGetValue(state.LastRailroadIndex, out var previousRailroad)
            && RouteFeeGroups.ToFlag(GetFeeGroup(player, previousRailroad)) == feeGroupFlag;
        var rejoinsPaidOpponent = isUnfriendlySegment
            && !continuesOpponentStretch
            && !startsNewTurn
            && additionalCost == 0
            && state.PointsLeftAfterOpponent is not null;
        var turnEndIsKnown = thisTurnIsKnown && (turnNumber == 1 || (turnNumber == 2 && startsNewTurn));
        if ((!continuesOpponentStretch && !rejoinsPaidOpponent) || turnEndIsKnown)
        {
            return additionalCost;
        }

        // Dots ridden since the player was last on an opponent's railroad: none when carrying on along it.
        var dotsOffOpponent = rejoinsPaidOpponent ? state.PointsLeftAfterOpponent!.Value - state.PointsLeftInCurrentTurn : 0;

        // The first turn with an unknown roll starts at a known dot, so it ends here only on a roll of exactly the dots
        // moved so far. Later turns could start anywhere: about 1 in an average turn's dots.
        var firstUnknownTurn = thisTurnIsKnown ? 2 : 1;
        var chanceTurnEndsHere = 0d;
        if (turnNumber == firstUnknownTurn && !startsNewTurn)
        {
            for (var dots = pointsUsedThisTurn - dotsOffOpponent; dots <= pointsUsedThisTurn; dots++)
            {
                chanceTurnEndsHere += DestinationApproachPlanner.ChanceOfRolling(player.LocomotiveType, dots);
            }
        }
        else
        {
            chanceTurnEndsHere = Math.Min(1d, (dotsOffOpponent + 1d) / Math.Max(1, futureTurnMovementCapacity));
        }

        return (int)Math.Round(feePerTurn * chanceTurnEndsHere);
    }

    /// <summary>Fees for riding the segments in order: each fee group is paid once per turn.</summary>
    private int PriceRoute(
        IReadOnlyList<RouteSegment> segments,
        Player player,
        int feeGroupsOwedThisTurn,
        int firstTurnMovementCapacity,
        int futureTurnMovementCapacity)
    {
        return CostRouteSegments(segments, player, feeGroupsOwedThisTurn, firstTurnMovementCapacity, futureTurnMovementCapacity)
            .Sum(cost => cost.FeeAdded);
    }

    private List<RouteSegmentCost> CostRouteSegments(
        IReadOnlyList<RouteSegment> segments,
        Player player,
        int feeGroupsOwedThisTurn,
        int firstTurnMovementCapacity,
        int futureTurnMovementCapacity)
    {
        var costs = new List<RouteSegmentCost>(segments.Count);
        var state = new RoutePlanningState(string.Empty, LastRailroadIndex: -1, PointsLeftInCurrentTurn: firstTurnMovementCapacity, PaidFeeGroups: feeGroupsOwedThisTurn);

        foreach (var segment in segments)
        {
            var startsTurn = costs.Count == 0 || state.PointsLeftInCurrentTurn <= 0;
            var startsNewTurnFees = state.PointsLeftInCurrentTurn <= 0;
            var pointsLeft = (startsNewTurnFees ? futureTurnMovementCapacity : state.PointsLeftInCurrentTurn) - 1;
            if (!RailroadsByIndex.TryGetValue(segment.RailroadIndex, out var railroad))
            {
                costs.Add(new RouteSegmentCost(startsTurn, 0, 0));
                state = new RoutePlanningState(segment.ToNodeId, segment.RailroadIndex, pointsLeft, startsNewTurnFees ? 0 : state.PaidFeeGroups);
                continue;
            }

            var fee = PlanTraversalFee(player, railroad, state, startsNewTurnFees);
            costs.Add(new RouteSegmentCost(startsTurn, fee.FeePerTurn, fee.FeeAdded));
            state = NextPlanningState(segment.ToNodeId, segment.RailroadIndex, pointsLeft, fee);
        }

        return costs;
    }

    private Route? FindShortestRoute(string startNodeId, string destNodeId, Player player)
    {
        if (string.Equals(startNodeId, destNodeId, StringComparison.OrdinalIgnoreCase))
        {
            return new Route([startNodeId], Array.Empty<RouteSegment>(), 0);
        }

        var queue = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var prev = new Dictionary<string, RouteGraphEdge>(StringComparer.OrdinalIgnoreCase);

        queue.Enqueue(startNodeId);
        visited.Add(startNodeId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (string.Equals(current, destNodeId, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (!_adjacency.TryGetValue(current, out var edges))
            {
                continue;
            }

            foreach (var edge in edges)
            {
                // Track already ridden on this trip can't be ridden again.
                if (edge.UsesAny(player.UsedSegments)
                    || !visited.Add(edge.ToNodeId))
                {
                    continue;
                }

                prev[edge.ToNodeId] = edge;
                queue.Enqueue(edge.ToNodeId);
            }
        }

        if (!visited.Contains(destNodeId))
        {
            return null;
        }

        var segmentStack = new Stack<RouteSegment>();
        var currentNode = destNodeId;

        while (!string.Equals(currentNode, startNodeId, StringComparison.OrdinalIgnoreCase))
        {
            if (!prev.TryGetValue(currentNode, out var edge))
            {
                return null;
            }

            segmentStack.Push(new RouteSegment { FromNodeId = edge.FromNodeId, ToNodeId = edge.ToNodeId, RailroadIndex = edge.RailroadIndex });
            currentNode = edge.FromNodeId;
        }

        var nodeIds = new List<string> { startNodeId };
        var segments = new List<RouteSegment>();

        while (segmentStack.Count > 0)
        {
            var segment = segmentStack.Pop();
            segments.Add(segment);
            nodeIds.Add(segment.ToNodeId);
        }

        return new Route(nodeIds, segments, 0);
    }

    /// <summary>
    /// The most direct route that keeps off opponents' railroads wherever it can: the fewest dots on opponents' track,
    /// then the fewest dots, on track not yet ridden this trip. Fees aren't weighed beyond that. Null when there's no way.
    /// </summary>
    private Route? FindDirectRoute(string startNodeId, string destNodeId, Player player)
    {
        // Any number of dots costs less than one dot on an opponent's railroad.
        const int OpponentDotCost = 10_000;

        var distances = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [startNodeId] = 0 };
        var previous = new Dictionary<string, RouteGraphEdge>(StringComparer.OrdinalIgnoreCase);
        var settled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new PriorityQueue<string, int>();
        queue.Enqueue(startNodeId, 0);

        while (queue.TryDequeue(out var nodeId, out var distance))
        {
            if (!settled.Add(nodeId))
            {
                continue;
            }

            if (string.Equals(nodeId, destNodeId, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            if (!_adjacency.TryGetValue(nodeId, out var edges))
            {
                continue;
            }

            foreach (var edge in edges)
            {
                // Track already ridden on this trip can't be ridden again.
                if (settled.Contains(edge.ToNodeId) || edge.UsesAny(player.UsedSegments))
                {
                    continue;
                }

                var next = distance + (IsUnfriendlyRailroadForPlayer(player, edge.RailroadIndex) ? OpponentDotCost : 1);
                if (distances.TryGetValue(edge.ToNodeId, out var known) && known <= next)
                {
                    continue;
                }

                distances[edge.ToNodeId] = next;
                previous[edge.ToNodeId] = edge;
                queue.Enqueue(edge.ToNodeId, next);
            }
        }

        if (!settled.Contains(destNodeId))
        {
            return null;
        }

        var segments = new List<RouteSegment>();
        for (var nodeId = destNodeId; !string.Equals(nodeId, startNodeId, StringComparison.OrdinalIgnoreCase); nodeId = previous[nodeId].FromNodeId)
        {
            var edge = previous[nodeId];
            segments.Add(new RouteSegment { FromNodeId = edge.FromNodeId, ToNodeId = edge.ToNodeId, RailroadIndex = edge.RailroadIndex });
        }

        segments.Reverse();
        var nodeIds = segments.Select(segment => segment.ToNodeId).Prepend(startNodeId).ToList();
        return new Route(
            nodeIds,
            segments,
            PriceRoute(segments, player, GetFeeGroupsOwedThisTurn(player), CurrentTurn.MovementRemaining, GetAverageMovementPerTurn(player.LocomotiveType)));
    }

    /// <summary>Average dots moved per turn, rounded the same way as the player's route suggestions.</summary>
    private static int GetAverageMovementPerTurn(LocomotiveType locomotiveType)
    {
        return locomotiveType switch
        {
            LocomotiveType.Superchief => 11,
            LocomotiveType.Express => 8,
            _ => 7
        };
    }

    private static bool IsRoutePlanningTimedOut(Stopwatch routePlanningStopwatch)
    {
        return routePlanningStopwatch.Elapsed >= RoutePlanningTimeLimit;
    }

    private static Route BuildRouteFromPlanningResult(
        RoutePlanningState startState,
        RoutePlanningDestinationChoice? bestDestination,
        Dictionary<RoutePlanningState, RoutePlanningPrevious> previous)
    {
        if (bestDestination is null)
        {
            return new Route([startState.NodeId], Array.Empty<RouteSegment>(), 0);
        }

        var nodeIds = new List<string>();
        var segments = new List<RouteSegment>();
        var current = bestDestination.Value.DestinationState;

        nodeIds.Add(current.NodeId);

        while (current != startState)
        {
            if (!previous.TryGetValue(current, out var previousEntry))
            {
                return new Route([startState.NodeId], Array.Empty<RouteSegment>(), 0);
            }

            if (segments.Count >= RoutePlanningMaximumSegments)
            {
                return new Route([startState.NodeId], Array.Empty<RouteSegment>(), 0);
            }

            segments.Add(new RouteSegment
            {
                FromNodeId = previousEntry.Edge.FromNodeId,
                ToNodeId = previousEntry.Edge.ToNodeId,
                RailroadIndex = previousEntry.Edge.RailroadIndex
            });
            current = previousEntry.PreviousState;
            nodeIds.Add(current.NodeId);
        }

        nodeIds.Reverse();
        segments.Reverse();

        return new Route(nodeIds, segments, bestDestination.Value.ArrivalCost.TotalCost);
    }

    /// <summary>Whether the path to <paramref name="state"/> already rides any of <paramref name="edge"/>'s track.</summary>
    private static bool PathContainsTrack(
        Dictionary<RoutePlanningState, RoutePlanningPrevious> previous,
        RoutePlanningState state,
        RouteGraphEdge edge,
        Stopwatch routePlanningStopwatch)
    {
        var currentState = state;

        while (!IsRoutePlanningTimedOut(routePlanningStopwatch)
            && previous.TryGetValue(currentState, out var previousEntry))
        {
            if (previousEntry.Edge.Track.Any(edge.Track.Contains))
            {
                return true;
            }

            currentState = previousEntry.PreviousState;
        }

        return false;
    }

    private HashSet<string> BuildFriendlyReachableNodesForRoutePlanning(
        string destinationNodeId,
        Player player,
        Stopwatch routePlanningStopwatch)
    {
        var reachableNodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(destinationNodeId))
        {
            return reachableNodes;
        }

        var queue = new Queue<string>();
        if (reachableNodes.Add(destinationNodeId))
        {
            queue.Enqueue(destinationNodeId);
        }

        while (queue.Count > 0)
        {
            if (IsRoutePlanningTimedOut(routePlanningStopwatch))
            {
                break;
            }

            var nodeId = queue.Dequeue();
            if (!_adjacency.TryGetValue(nodeId, out var outgoingEdges))
            {
                continue;
            }

            foreach (var edge in outgoingEdges)
            {
                if (IsRoutePlanningTimedOut(routePlanningStopwatch))
                {
                    break;
                }

                if (IsUnfriendlyRailroadForPlayer(player, edge.RailroadIndex)
                    || !reachableNodes.Add(edge.ToNodeId))
                {
                    continue;
                }

                queue.Enqueue(edge.ToNodeId);
            }
        }

        return reachableNodes;
    }

    /// <summary>The fewest dots from each node to <paramref name="nodeId"/>, on any railroad.</summary>
    private Dictionary<string, int> CountDotsTo(string nodeId)
    {
        var dots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase) { [nodeId] = 0 };
        var queue = new Queue<string>();
        queue.Enqueue(nodeId);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!_adjacency.TryGetValue(current, out var edges))
            {
                continue;
            }

            foreach (var edge in edges)
            {
                if (dots.TryAdd(edge.ToNodeId, dots[current] + 1))
                {
                    queue.Enqueue(edge.ToNodeId);
                }
            }
        }

        return dots;
    }

    private int CalculateHostileExitPenalty(
        Player player,
        RoutePlanningState state,
        IReadOnlyList<RouteGraphEdge> outgoingEdges,
        bool candidateIsUnfriendly,
        HashSet<string> friendlyDestinationReachableNodes)
    {
        if (friendlyDestinationReachableNodes.Count == 0 || !candidateIsUnfriendly)
        {
            return 0;
        }

        return HasFriendlyConnectedExit(player, state, outgoingEdges, friendlyDestinationReachableNodes)
            ? RoutePlanningHostileExitPenalty
            : 0;
    }

    private RoutePlanningExitAnalysis CalculateDestinationExitAnalysis(
        Player player,
        RoutePlanningState destinationState,
        RoutePlanningCostKey arrivalCost,
        int movementPointsPerTurn,
        bool arrivesWithThisTurnsDice,
        Stopwatch routePlanningStopwatch)
    {
        if (IsRoutePlanningTimedOut(routePlanningStopwatch))
        {
            return new RoutePlanningExitAnalysis(0d, 0, 0d);
        }

        var worstCaseExitCost = CalculateDestinationExitCost(player, destinationState, movementPointsPerTurn, routePlanningStopwatch);
        if (IsRoutePlanningTimedOut(routePlanningStopwatch))
        {
            return new RoutePlanningExitAnalysis(0d, 0, 0d);
        }

        if (worstCaseExitCost <= 0)
        {
            return new RoutePlanningExitAnalysis(0d, 0, 0d);
        }

        var bonusOutProbability = arrivesWithThisTurnsDice
            ? CalculateBonusOutProbability(player, destinationState, arrivalCost, routePlanningStopwatch)
            : 0d;
        var expectedExitCost = worstCaseExitCost * (1d - bonusOutProbability);
        return new RoutePlanningExitAnalysis(expectedExitCost, worstCaseExitCost, bonusOutProbability);
    }

    private int CalculateDestinationExitCost(Player player, RoutePlanningState destinationState, int movementPointsPerTurn, Stopwatch routePlanningStopwatch)
    {
        if (!ArrivedOnUnfriendlyRailroad(player, destinationState)
            || !IsUnfriendlyDestinationForPlayer(player, destinationState))
        {
            return 0;
        }

        // Exiting starts a fresh turn.
        var startState = new RoutePlanningState(
            destinationState.NodeId,
            destinationState.LastRailroadIndex,
            PointsLeftInCurrentTurn: 0,
            KeepsGrandfather: destinationState.KeepsGrandfather);
        var estimatedStateCapacity = Math.Clamp(_adjacency.Count, 64, 256);
        var priorityQueue = new PriorityQueue<RoutePlanningState, (int WeightedCost, int TotalCost, int TotalTurns, int TotalSegments)>(estimatedStateCapacity);
        var bestCosts = new Dictionary<RoutePlanningState, RoutePlanningCostKey>(estimatedStateCapacity)
        {
            [startState] = new RoutePlanningCostKey(0, 0, 0, 0)
        };
        var settledStates = new HashSet<RoutePlanningState>(estimatedStateCapacity);

        priorityQueue.Enqueue(startState, (0, 0, 0, 0));

        while (priorityQueue.Count > 0)
        {
            if (IsRoutePlanningTimedOut(routePlanningStopwatch))
            {
                break;
            }

            var state = priorityQueue.Dequeue();
            if (!bestCosts.TryGetValue(state, out var stateCost) || !settledStates.Add(state))
            {
                continue;
            }

            if (state != startState && !ArrivedOnUnfriendlyRailroad(player, state))
            {
                return stateCost.TotalCost;
            }

            if (!_adjacency.TryGetValue(state.NodeId, out var edges))
            {
                continue;
            }

            foreach (var edge in edges)
            {
                if (IsRoutePlanningTimedOut(routePlanningStopwatch))
                {
                    break;
                }

                if (!RailroadsByIndex.TryGetValue(edge.RailroadIndex, out var railroad))
                {
                    continue;
                }

                var exhaustedTurnCapacity = state.PointsLeftInCurrentTurn <= 0;
                var startsNewTurn = exhaustedTurnCapacity;
                var turnsAdded = startsNewTurn ? 1 : 0;
                var fee = PlanTraversalFee(player, railroad, state, startsNewTurnFees: startsNewTurn);
                var additionalCost = fee.FeeAdded;
                var nextPointsLeft = (startsNewTurn ? movementPointsPerTurn : state.PointsLeftInCurrentTurn) - 1;
                var nextState = NextPlanningState(edge.ToNodeId, edge.RailroadIndex, nextPointsLeft, fee);
                var candidateCost = new RoutePlanningCostKey(
                    TotalCost: stateCost.TotalCost + additionalCost,
                    WeightedCost: stateCost.WeightedCost + additionalCost,
                    TotalTurns: stateCost.TotalTurns + turnsAdded,
                    TotalSegments: stateCost.TotalSegments + 1);

                if (bestCosts.TryGetValue(nextState, out var existingCost)
                    && !IsBetterRouteCost(candidateCost, existingCost))
                {
                    continue;
                }

                bestCosts[nextState] = candidateCost;
                priorityQueue.Enqueue(nextState, (candidateCost.WeightedCost, candidateCost.TotalCost, candidateCost.TotalTurns, candidateCost.TotalSegments));
            }
        }

        return int.MaxValue / 4;
    }

    private bool HasFriendlyConnectedExit(
        Player player,
        RoutePlanningState state,
        IReadOnlyList<RouteGraphEdge> outgoingEdges,
        HashSet<string> friendlyDestinationReachableNodes)
    {
        foreach (var edge in outgoingEdges)
        {
            if (!IsUnfriendlyRailroadFrom(player, state, edge.RailroadIndex)
                && friendlyDestinationReachableNodes.Contains(edge.ToNodeId))
            {
                return true;
            }
        }

        return false;
    }

    private double CalculateBonusOutProbability(Player player, RoutePlanningState destinationState, RoutePlanningCostKey arrivalCost, Stopwatch routePlanningStopwatch)
    {
        if (IsRoutePlanningTimedOut(routePlanningStopwatch))
        {
            return 0d;
        }

        if (player != CurrentTurn.ActivePlayer
            || CurrentTurn.Phase != TurnPhase.Move
            || arrivalCost.TotalTurns != 1)
        {
            return 0d;
        }

        var minimumEscapeSegments = CalculateMinimumBonusOutSegments(player, destinationState, routePlanningStopwatch);
        if (!minimumEscapeSegments.HasValue)
        {
            return 0d;
        }

        var whiteDiceTotal = CurrentTurn.DiceResult?.WhiteDice.Sum() ?? 0;
        if (player.LocomotiveType == LocomotiveType.Superchief
            && CurrentTurn.DiceResult?.RedDie is int redDie
            && whiteDiceTotal > 0)
        {
            return arrivalCost.TotalSegments <= whiteDiceTotal && redDie >= minimumEscapeSegments.Value
                ? 1d
                : 0d;
        }

        if (!CurrentTurn.BonusRollAvailable)
        {
            return 0d;
        }

        var successCount = Enumerable.Range(1, 6).Count(distance => distance >= minimumEscapeSegments.Value);
        return successCount / 6d;
    }

    private int? CalculateMinimumBonusOutSegments(Player player, RoutePlanningState destinationState, Stopwatch routePlanningStopwatch)
    {
        if (!ArrivedOnUnfriendlyRailroad(player, destinationState))
        {
            return 0;
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            BuildNodeRailroadKey(destinationState.NodeId, destinationState.LastRailroadIndex)
        };
        var queue = new Queue<(string NodeId, int RailroadIndex, int SegmentsUsed)>();
        queue.Enqueue((destinationState.NodeId, destinationState.LastRailroadIndex, 0));

        while (queue.Count > 0)
        {
            if (IsRoutePlanningTimedOut(routePlanningStopwatch))
            {
                break;
            }

            var state = queue.Dequeue();
            if (!_adjacency.TryGetValue(state.NodeId, out var edges))
            {
                continue;
            }

            foreach (var edge in edges)
            {
                if (IsRoutePlanningTimedOut(routePlanningStopwatch))
                {
                    break;
                }

                var nextSegmentsUsed = state.SegmentsUsed + 1;
                // Reaching a junction with the player's own or public track is enough: next turn starts on it, and
                // only railroads ridden during a turn are charged.
                if (!IsUnfriendlyRailroadFrom(player, destinationState, edge.RailroadIndex))
                {
                    return state.SegmentsUsed;
                }

                if (edge.RailroadIndex != destinationState.LastRailroadIndex)
                {
                    continue;
                }

                var nextStateKey = BuildNodeRailroadKey(edge.ToNodeId, edge.RailroadIndex);
                if (visited.Add(nextStateKey))
                {
                    queue.Enqueue((edge.ToNodeId, edge.RailroadIndex, nextSegmentsUsed));
                }
            }
        }

        return null;
    }

    private bool IsUnfriendlyDestinationForPlayer(Player player, RoutePlanningState destinationState)
    {
        if (!_adjacency.TryGetValue(destinationState.NodeId, out var edges) || edges.Count == 0)
        {
            return false;
        }

        foreach (var edge in edges)
        {
            if (!IsUnfriendlyRailroadFrom(player, destinationState, edge.RailroadIndex))
            {
                return false;
            }
        }

        return true;
    }

    private bool IsUnfriendlyRailroadForPlayer(Player player, int railroadIndex)
    {
        RailroadsByIndex.TryGetValue(railroadIndex, out var railroad);
        return railroad?.Owner is not null
            && railroad.Owner != player
            && !player.GrandfatheredRailroadFees.ContainsKey(railroadIndex);
    }

    private RoutePlanningTieBreakAnalysis CalculateTieBreakAnalysis(
        Player player,
        RoutePlanningState startState,
        RoutePlanningState destinationState,
        Dictionary<RoutePlanningState, RoutePlanningPrevious> previous,
        Dictionary<int, decimal> opponentStrengths)
    {
        var ownerCounts = new Dictionary<int, int>();
        var currentState = destinationState;

        while (currentState != startState)
        {
            if (!previous.TryGetValue(currentState, out var previousEntry))
            {
                break;
            }

            if (previousEntry.TotalCostAdded > 0)
            {
                RailroadsByIndex.TryGetValue(previousEntry.Edge.RailroadIndex, out var railroad);
                if (railroad?.Owner is not null && railroad.Owner != player && !IsGrandfatheredFrom(player, previousEntry.PreviousState, railroad.Index))
                {
                    ownerCounts[railroad.Owner.Index] = ownerCounts.GetValueOrDefault(railroad.Owner.Index) + 1;
                }
            }

            currentState = previousEntry.PreviousState;
        }

        if (ownerCounts.Count == 0)
        {
            return RoutePlanningTieBreakAnalysis.Empty;
        }

        // One entry per payment, strongest owner first, so routes compare by how much they feed the front runners.
        var paidOwnerStrengths = ownerCounts
            .SelectMany(pair => Enumerable.Repeat(opponentStrengths.GetValueOrDefault(pair.Key), pair.Value))
            .OrderByDescending(strength => strength)
            .ToArray();

        return new RoutePlanningTieBreakAnalysis(paidOwnerStrengths, ownerCounts.Values.Max());
    }

    /// <summary>
    /// Each opponent's strength: their earning power over the cash they still need to win (see
    /// <see cref="CashToWinPerEarningPower"/>, inverted), so the opponent closest to winning is the strongest.
    /// </summary>
    private Dictionary<int, decimal> BuildOpponentStrengths(
        Player player,
        IReadOnlyList<RoutePlanningCityCoverageEntry> cityCoverage,
        Dictionary<int, RoutePlanningNetworkMetrics> networkMetricsByPlayerIndex)
    {
        return Players
            .Where(opponent => opponent != player && !opponent.IsBankrupt)
            .ToDictionary(
                opponent => opponent.Index,
                opponent => 1m / (1m + CashToWinPerEarningPower(opponent, cityCoverage, networkMetricsByPlayerIndex)));
    }

    /// <summary>
    /// Roughly how far an opponent is from winning: the cash they still need to win, over how fast their railroads earn
    /// it, so a cash-poor player with a far better network can be closer than a richer one. Earning power is access plus
    /// twice monopoly: a monopoly city is one they never pay to reach and everyone else pays them to.
    /// </summary>
    private decimal CashToWinPerEarningPower(
        Player opponent,
        IReadOnlyList<RoutePlanningCityCoverageEntry> cityCoverage,
        Dictionary<int, RoutePlanningNetworkMetrics> networkMetricsByPlayerIndex)
    {
        var metrics = GetRoutePlanningNetworkMetrics(opponent.Index, cityCoverage, networkMetricsByPlayerIndex);
        var earningPower = metrics.AccessibleDestinationPercent + 2 * metrics.MonopolyDestinationPercent;
        var cashToWin = Math.Max(0, _settings.WinningCash - Math.Max(0, opponent.Cash));
        return cashToWin / Math.Max(1m, earningPower);
    }

    /// <summary>The opponent closest to winning, whom route planning avoids paying; see the overload.</summary>
    internal int? FindFrontRunner(Player player)
    {
        return FindFrontRunner(player, RoutePlanningCityCoverage, new Dictionary<int, RoutePlanningNetworkMetrics>());
    }

    /// <summary>
    /// The opponent closest to winning. Once anyone has announcing cash only cash counts: it's the richest of them (the
    /// bigger access plus monopoly breaks an exact tie). Before that it's the opponent who needs the least cash to win
    /// for their earning power (see <see cref="CashToWinPerEarningPower"/>), so a cash-poor player with a far better
    /// network leads early and cash counts for more as players near winning; nobody when the top two are level. Null
    /// when there's none.
    /// </summary>
    private int? FindFrontRunner(
        Player player,
        IReadOnlyList<RoutePlanningCityCoverageEntry> cityCoverage,
        Dictionary<int, RoutePlanningNetworkMetrics> networkMetricsByPlayerIndex)
    {
        var opponents = Players.Where(opponent => opponent != player && !opponent.IsBankrupt).ToList();
        if (opponents.Count == 0)
        {
            return null;
        }

        decimal Network(Player opponent)
        {
            var metrics = GetRoutePlanningNetworkMetrics(opponent.Index, cityCoverage, networkMetricsByPlayerIndex);
            return metrics.AccessibleDestinationPercent + metrics.MonopolyDestinationPercent;
        }

        var announced = opponents.Where(opponent => opponent.Cash >= _settings.AnnouncingCash).ToList();
        if (announced.Count == 0)
        {
            // Two opponents equally far from winning: nobody is out in front.
            var ranked = opponents
                .Select(opponent => (opponent.Index, ToWin: CashToWinPerEarningPower(opponent, cityCoverage, networkMetricsByPlayerIndex)))
                .OrderBy(entry => entry.ToWin)
                .ToList();
            return ranked.Count > 1 && ranked[0].ToWin == ranked[1].ToWin ? null : ranked[0].Index;
        }

        return announced
            .OrderByDescending(opponent => opponent.Cash)
            .ThenByDescending(Network)
            .First()
            .Index;
    }

    private RoutePlanningNetworkMetrics GetRoutePlanningNetworkMetrics(
        int playerIndex,
        IReadOnlyList<RoutePlanningCityCoverageEntry> cityCoverage,
        Dictionary<int, RoutePlanningNetworkMetrics> networkMetricsByPlayerIndex)
    {
        if (networkMetricsByPlayerIndex.TryGetValue(playerIndex, out var existingMetrics))
        {
            return existingMetrics;
        }

        var ownedRailroadIndices = Players[playerIndex].OwnedRailroads.Select(railroad => railroad.Index).ToHashSet();
        var metrics = new RoutePlanningNetworkMetrics(
            AccessibleDestinationPercent: Math.Round(cityCoverage
                .Where(entry => entry.ServingRailroads.Overlaps(ownedRailroadIndices))
                .Sum(entry => entry.GlobalAccessPercentage), 1, MidpointRounding.AwayFromZero),
            MonopolyDestinationPercent: Math.Round(cityCoverage
                .Where(entry => entry.ServingRailroads.Count > 0 && entry.ServingRailroads.All(ownedRailroadIndices.Contains))
                .Sum(entry => entry.GlobalAccessPercentage), 1, MidpointRounding.AwayFromZero));

        networkMetricsByPlayerIndex[playerIndex] = metrics;
        return metrics;
    }

    private List<RoutePlanningCityCoverageEntry> BuildRoutePlanningCityCoverage()
    {
        var regionIndexByCode = MapDefinition.Regions
            .ToDictionary(region => region.Code, region => region.Index, StringComparer.OrdinalIgnoreCase);
        var globalAccessByCity = BuildRoutePlanningGlobalCityAccessPercentages(regionIndexByCode);
        var withinRegionAccessByCity = BuildRoutePlanningWithinRegionCityAccessPercentages(regionIndexByCode);
        var coverage = new List<RoutePlanningCityCoverageEntry>();

        foreach (var city in MapDefinition.Cities)
        {
            if (!city.MapDotIndex.HasValue || !regionIndexByCode.TryGetValue(city.RegionCode, out var regionIndex))
            {
                continue;
            }

            var servingRailroads = MapDefinition.RailroadRouteSegments
                .Where(segment => RoutePlanningSegmentTouchesCity(segment, regionIndex, city.MapDotIndex.Value))
                .Select(segment => segment.RailroadIndex)
                .ToHashSet();
            var cityKey = BuildRoutePlanningCityKey(city);
            coverage.Add(new RoutePlanningCityCoverageEntry(
                city.RegionCode,
                cityKey,
                servingRailroads,
                withinRegionAccessByCity.TryGetValue(cityKey, out var withinRegionPercentage) ? withinRegionPercentage : 0m,
                globalAccessByCity.TryGetValue(cityKey, out var globalAccessPercentage) ? globalAccessPercentage : 0m));
        }

        return coverage;
    }

    private Dictionary<string, decimal> BuildRoutePlanningGlobalCityAccessPercentages(IReadOnlyDictionary<string, int> regionIndexByCode)
    {
        var regionWeights = BuildRoutePlanningRegionProbabilityByCode(regionIndexByCode);
        var withinRegionWeights = BuildRoutePlanningWithinRegionCityAccessPercentages(regionIndexByCode);

        return withinRegionWeights.ToDictionary(
            entry => entry.Key,
            entry =>
            {
                var separatorIndex = entry.Key.IndexOf(':');
                var regionCode = separatorIndex >= 0 ? entry.Key[..separatorIndex] : string.Empty;
                return regionWeights.TryGetValue(regionCode, out var regionWeight)
                    ? Math.Round(regionWeight * entry.Value / 100m, 2, MidpointRounding.AwayFromZero)
                    : 0m;
            },
            StringComparer.OrdinalIgnoreCase);
    }

    private Dictionary<string, decimal> BuildRoutePlanningWithinRegionCityAccessPercentages(IReadOnlyDictionary<string, int> regionIndexByCode)
    {
        return MapDefinition.Cities
            .Where(city => city.MapDotIndex.HasValue && regionIndexByCode.ContainsKey(city.RegionCode))
            .GroupBy(city => city.RegionCode, StringComparer.OrdinalIgnoreCase)
            .SelectMany(group =>
            {
                var weightedCities = group.Where(city => city.Probability.HasValue && city.Probability.Value > 0).ToList();
                if (weightedCities.Count > 0)
                {
                    return group.Select(city => new KeyValuePair<string, decimal>(
                        BuildRoutePlanningCityKey(city),
                        city.Probability.HasValue
                            ? Math.Round((decimal)city.Probability.Value, 2, MidpointRounding.AwayFromZero)
                            : 0m));
                }

                var uniformWeight = group.Any()
                    ? Math.Round(100m / group.Count(), 2, MidpointRounding.AwayFromZero)
                    : 0m;
                return group.Select(city => new KeyValuePair<string, decimal>(BuildRoutePlanningCityKey(city), uniformWeight));
            })
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
    }

    private Dictionary<string, decimal> BuildRoutePlanningRegionProbabilityByCode(IReadOnlyDictionary<string, int> regionIndexByCode)
    {
        var weightedRegions = MapDefinition.Regions.Where(region => region.Probability.HasValue && region.Probability.Value > 0).ToList();
        if (weightedRegions.Count > 0)
        {
            return weightedRegions.ToDictionary(
                region => region.Code,
                region => Math.Round((decimal)region.Probability!.Value, 3, MidpointRounding.AwayFromZero),
                StringComparer.OrdinalIgnoreCase);
        }

        var cityCountByRegion = MapDefinition.Cities
            .Where(city => city.MapDotIndex.HasValue && regionIndexByCode.ContainsKey(city.RegionCode))
            .GroupBy(city => city.RegionCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        var totalCityCount = cityCountByRegion.Values.Sum();

        return cityCountByRegion.ToDictionary(
            entry => entry.Key,
            entry => totalCityCount == 0 ? 0m : Math.Round(entry.Value * 100m / totalCityCount, 3, MidpointRounding.AwayFromZero),
            StringComparer.OrdinalIgnoreCase);
    }

    private static bool RoutePlanningSegmentTouchesCity(RailroadRouteSegmentDefinition segment, int regionIndex, int dotIndex)
    {
        return (segment.StartRegionIndex == regionIndex && segment.StartDotIndex == dotIndex)
            || (segment.EndRegionIndex == regionIndex && segment.EndDotIndex == dotIndex);
    }

    private static string BuildRoutePlanningCityKey(CityDefinition city)
    {
        return string.Concat(city.RegionCode, ":", city.Name);
    }

    private static bool IsBetterRouteDestination(RoutePlanningDestinationChoice candidate, RoutePlanningDestinationChoice current)
    {
        if (candidate.CombinedWeightedCost != current.CombinedWeightedCost)
        {
            return candidate.CombinedWeightedCost < current.CombinedWeightedCost;
        }

        if (candidate.CombinedCost != current.CombinedCost)
        {
            return candidate.CombinedCost < current.CombinedCost;
        }

        if (candidate.ExitAnalysis.WorstCaseExitCost != current.ExitAnalysis.WorstCaseExitCost)
        {
            return candidate.ExitAnalysis.WorstCaseExitCost < current.ExitAnalysis.WorstCaseExitCost;
        }

        if (candidate.ExitAnalysis.BonusOutProbability != current.ExitAnalysis.BonusOutProbability)
        {
            return candidate.ExitAnalysis.BonusOutProbability > current.ExitAnalysis.BonusOutProbability;
        }

        // Prefer paying weaker opponents: compare payments strongest owner first (fewer payments wins a tie).
        var strengthComparison = ComparePaidOwnerStrengths(candidate.TieBreakAnalysis.PaidOwnerStrengths, current.TieBreakAnalysis.PaidOwnerStrengths);
        if (strengthComparison != 0)
        {
            return strengthComparison < 0;
        }

        // A true toss-up between equally strong owners: spread the payments rather than paying one owner twice.
        if (candidate.TieBreakAnalysis.MaxPaymentsToSingleOwner != current.TieBreakAnalysis.MaxPaymentsToSingleOwner)
        {
            return candidate.TieBreakAnalysis.MaxPaymentsToSingleOwner < current.TieBreakAnalysis.MaxPaymentsToSingleOwner;
        }

        return IsBetterRouteCost(candidate.ArrivalCost, current.ArrivalCost);
    }

    private static bool IsBetterRouteCost(RoutePlanningCostKey candidate, RoutePlanningCostKey current)
    {
        if (candidate.WeightedCost != current.WeightedCost)
        {
            return candidate.WeightedCost < current.WeightedCost;
        }

        if (candidate.TotalCost != current.TotalCost)
        {
            return candidate.TotalCost < current.TotalCost;
        }

        if (candidate.TotalTurns != current.TotalTurns)
        {
            return candidate.TotalTurns < current.TotalTurns;
        }

        // Same cost and turns: stay on friendly railroads as long as possible.
        if (candidate.UnfriendlySegments != current.UnfriendlySegments)
        {
            return candidate.UnfriendlySegments < current.UnfriendlySegments;
        }

        return candidate.TotalSegments < current.TotalSegments;
    }

    private static string BuildNodeRailroadKey(string nodeId, int railroadIndex)
    {
        return string.Concat(nodeId, "|", railroadIndex.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Compares strongest-first owner strengths; when one list is a prefix of the other, fewer payments is lower.</summary>
    private static int ComparePaidOwnerStrengths(IReadOnlyList<decimal> left, IReadOnlyList<decimal> right)
    {
        var count = Math.Min(left.Count, right.Count);
        for (var index = 0; index < count; index++)
        {
            var comparison = left[index].CompareTo(right[index]);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        return left.Count.CompareTo(right.Count);
    }

    #endregion
}

/// <summary>
/// Internal edge in the route graph.
/// </summary>
internal sealed class RouteGraphEdge
{
    public string FromNodeId { get; }
    public string ToNodeId { get; }
    public int RailroadIndex { get; }

    /// <summary>The pieces of track the edge covers: one, or two or more through a junction.</summary>
    public IReadOnlyList<SegmentKey> Track { get; }

    public RouteGraphEdge(string fromNodeId, string toNodeId, int railroadIndex)
        : this(new MovementLink(railroadIndex, [fromNodeId, toNodeId]))
    {
    }

    public RouteGraphEdge(MovementLink link)
    {
        FromNodeId = link.FromNodeId;
        ToNodeId = link.ToNodeId;
        RailroadIndex = link.RailroadIndex;
        Track = link.TrackNodeIds
            .Zip(link.TrackNodeIds.Skip(1), (from, to) => new SegmentKey(from, to, link.RailroadIndex))
            .ToList();
    }

    /// <summary>Whether any of the edge's track is in <paramref name="usedTrack"/>.</summary>
    public bool UsesAny(IReadOnlySet<SegmentKey> usedTrack) => Track.Any(usedTrack.Contains);
}

internal sealed class FeeBucket(Player? owner, int feeAmount)
{
    public Player? Owner { get; } = owner;
    public List<int> Railroads { get; } = new();
    /// <summary>The rate each railroad in <see cref="Railroads"/> was ridden at; the bucket's fee is the highest.</summary>
    public Dictionary<int, int> RailroadRates { get; } = new();
    public int FeeAmount { get; set; } = feeAmount;
}

internal sealed class FeeCalculation(bool usesPublicFee, bool usesPrivateFee, Dictionary<int, FeeBucket> opponentBuckets)
{
    public bool UsesPublicFee { get; } = usesPublicFee;
    public bool UsesPrivateFee { get; } = usesPrivateFee;
    public Dictionary<int, FeeBucket> OpponentBuckets { get; } = opponentBuckets;
    public bool HasCharges => UsesPublicFee || UsesPrivateFee || OpponentBuckets.Count > 0;
}

/// <param name="PaidFeeGroups">Fee groups already paid in the current turn (see <see cref="RouteFeeGroups.ToFlag"/>).</param>
/// <param name="ReducedFeeGroup">The fee group paid only a grandfathered rate so far this turn, or 0.</param>
/// <param name="ReducedFee">What <paramref name="ReducedFeeGroup"/> was paid.</param>
/// <param name="KeepsGrandfather">
/// The player is still grandfathered on <paramref name="LastRailroadIndex"/>: everything ridden so far was that railroad.
/// </param>
/// <param name="StaysEstablished">
/// Everything ridden so far was <paramref name="LastRailroadIndex"/>, an established railroad that runs to the
/// destination (see <c>GameEngine.FindEstablishedRailroadsToDestination</c>).
/// </param>
/// <param name="PointsLeftAfterOpponent">
/// <paramref name="PointsLeftInCurrentTurn"/> after the last dot ridden on an opponent's railroad this turn, or null when
/// there's none, to price getting back on one already paid for.
/// </param>
internal readonly record struct RoutePlanningState(
    string NodeId,
    int LastRailroadIndex,
    int PointsLeftInCurrentTurn,
    int PaidFeeGroups = 0,
    int ReducedFeeGroup = 0,
    int ReducedFee = 0,
    bool KeepsGrandfather = false,
    bool StaysEstablished = false,
    int? PointsLeftAfterOpponent = null);

/// <summary>What riding one dot adds to the turn's fees, and the turn's fee state after it.</summary>
internal readonly record struct RoutePlanningFeeStep(
    int FeeAdded,
    int FeePerTurn,
    bool Grandfathered,
    int PaidFeeGroups,
    int ReducedFeeGroup,
    int ReducedFee);

/// <summary>
/// Fees are charged once per turn per group: public railroads, the player's own railroads (in the public group unless
/// <see cref="GameSettings.ChargePublicAndOwnFeesSeparately"/> is on), and each opponent owner. Route planning charges a fee when a turn starts or when the route switches into a different group, so
/// switching between railroads in the same group (e.g. two public railroads) is free. Returning to a group already
/// used earlier in the turn is charged again; that over-estimate is rare and keeps the search state small.
/// </summary>
internal static class RouteFeeGroups
{
    public const int Public = -1;
    public const int Private = -2;

    /// <summary>Opponent groups are keyed by the owner's player index.</summary>
    public static int ForOpponent(int ownerPlayerIndex) => ownerPlayerIndex;

    /// <summary>A bit per fee group, so the groups paid in a turn fit in one int (public, private, then players).</summary>
    public static int ToFlag(int feeGroup) => 1 << (feeGroup - Private);
}

/// <param name="UnfriendlySegments">Dots ridden on opponents' railroads; fewer wins a tie.</param>
internal readonly record struct RoutePlanningCostKey(int TotalCost, int WeightedCost, int TotalTurns, int TotalSegments, int UnfriendlySegments = 0);

internal readonly record struct RoutePlanningDestinationChoice(
    RoutePlanningState DestinationState,
    RoutePlanningCostKey ArrivalCost,
    RoutePlanningExitAnalysis ExitAnalysis,
    RoutePlanningTieBreakAnalysis TieBreakAnalysis)
{
    public double CombinedCost => ArrivalCost.TotalCost + ExitAnalysis.ExpectedExitCost;
    public double CombinedWeightedCost => ArrivalCost.WeightedCost + ExitAnalysis.ExpectedExitCost;
}

internal readonly record struct RoutePlanningPrevious(RoutePlanningState PreviousState, RouteGraphEdge Edge, int TotalCostAdded);

internal readonly record struct RoutePlanningExitAnalysis(
    double ExpectedExitCost,
    int WorstCaseExitCost,
    double BonusOutProbability);

/// <param name="PaidOwnerStrengths">Strength of the owner for each fee payment on the route, strongest first.</param>
internal readonly record struct RoutePlanningTieBreakAnalysis(
    IReadOnlyList<decimal> PaidOwnerStrengths,
    int MaxPaymentsToSingleOwner)
{
    public static RoutePlanningTieBreakAnalysis Empty { get; } = new([], 0);
}

internal readonly record struct RoutePlanningNetworkMetrics(decimal AccessibleDestinationPercent, decimal MonopolyDestinationPercent);

internal readonly record struct RoutePlanningCityCoverageEntry(
    string RegionCode,
    string CityKey,
    HashSet<int> ServingRailroads,
    decimal WithinRegionPercentage,
    decimal GlobalAccessPercentage);
