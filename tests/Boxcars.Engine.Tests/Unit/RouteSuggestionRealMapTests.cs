using System.Runtime.CompilerServices;
using Boxcars.Data.Maps;
using Boxcars.Engine.Data.Maps;
using Boxcars.Engine.Domain;
using Boxcars.Engine.Persistence;
using Boxcars.Engine.Tests.TestDoubles;
using Boxcars.Services.Maps;
using Xunit.Abstractions;

namespace Boxcars.Engine.Tests.Unit;

/// <summary>
/// Bot route planning on positions taken from real games on the standard map.
/// </summary>
[Collection(RoutePlanningCollection.Name)]
public class RouteSuggestionRealMapTests(ITestOutputHelper output)
{
    [Fact]
    public void SuggestRoute_LosAngelesToAtlantaWithMostRailroadsOwned_FindsAPricedRoute()
    {
        // All railroads sold. El Cheapo (Superchief) is at Los Angeles with 1 dot of bonus left, has ridden
        // railroad 14 this turn, and is headed to Atlanta, which their SAL serves. The planner used to reject every
        // way into Atlanta and fall back to the fee-blind shortest path, reported as costing $0.
        var engine = CreateEngine(StandardGameOwners);
        var player = PlaceActivePlayer(engine, "El Cheapo", "Los Angeles", "Atlanta", LocomotiveType.Superchief, movementRemaining: 1);
        engine.CurrentTurn.RailroadsRiddenThisTurn.Add(14);

        var route = engine.SuggestRoute();
        WriteRoute(engine, player, route);

        // AT&SF (Pooper) for one turn and thermous's SP and CRI&P for one, then El Cheapo's own railroads into
        // Atlanta. At 48 dots it's longer than the 40-dot limit the planner used to have.
        Assert.Equal(FindCityNode(engine, "Atlanta"), route.NodeIds[^1]);
        Assert.Equal(24_000, route.TotalCost);
    }

    [Fact]
    public void SuggestRoute_ChesapeakeToSacramento_GetsOntoOwnRailroadsAndStaysThere()
    {
        // Issue #69: Connecto (Superchief, all railroads sold) on thermous's C&O west of Norfolk, headed to
        // Sacramento. Its own IC and SP cross the country, but that route is 48 dots and the planner used to drop
        // anything over 40, so it rode 24 dots of thermous's C&O, CB&Q and UP instead.
        var engine = CreateEngine(LateGameOwners);
        var player = PlaceActivePlayer(engine, "Connecto", "Norfolk", "Sacramento", LocomotiveType.Superchief, movementRemaining: 7);
        player.CurrentNodeId = "2:10";

        var route = engine.SuggestRoute();
        WriteRoute(engine, player, route);

        Assert.Equal(FindCityNode(engine, "Sacramento"), route.NodeIds[^1]);
        // Four dots of C&O to reach its own IC, then nothing but its own railroads.
        Assert.Equal(4, CountOpponentDots(engine, player, route));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(10)]
    [InlineData(14)]
    public void SuggestRoute_UnionPacificToRichmond_TakesTheShortestWayOntoOwnRailroads(int movementRemaining)
    {
        // Issue #70: Connecto on thermous's UP, seven dots from its own SLSF, headed to Richmond. With a bigger roll
        // the planner used to stay on thermous's lines for the whole turn, since that turn's fee was already paid.
        var engine = CreateEngine(LateGameOwners);
        var player = PlaceActivePlayer(engine, "Connecto", "Sacramento", "Richmond", LocomotiveType.Superchief, movementRemaining);
        player.CurrentNodeId = "6:8";

        var route = engine.SuggestRoute();
        WriteRoute(engine, player, route);

        Assert.Equal(FindCityNode(engine, "Richmond"), route.NodeIds[^1]);
        Assert.Equal(7, CountOpponentDots(engine, player, route));
    }

    private static int CountOpponentDots(Boxcars.Engine.Domain.GameEngine engine, Player player, Route route)
    {
        return route.Segments.Count(segment =>
            engine.Railroads.First(railroad => railroad.Index == segment.RailroadIndex).Owner is { } owner && owner != player);
    }

    [Fact]
    public void SuggestRoute_KansasCityToColumbus_StaysOnOwnRailroadsUntilTheLastDot()
    {
        // thermous (Superchief) is on CRI&P west of Kansas City with 8 to move (white 3, red 5), headed to
        // Columbus, which only opponents serve. The suggestion used to exhaust its search budget and fall back to
        // the fee-blind shortest path, hopping onto Pooper's AT&SF for the last dot of the turn.
        var engine = CreateEngine(StandardGameOwners);
        var player = PlaceActivePlayer(engine, "thermous", "San Diego", "Columbus", LocomotiveType.Superchief, movementRemaining: 8);
        player.CurrentNodeId = "4:66";
        engine.CurrentTurn.DiceResult = new DiceResult([1, 2], 5);
        // Track already ridden on this trip (from San Diego), which can't be ridden again.
        foreach (var segmentKey in new[]
        {
            "7:41|7:42|14", "7:42|7:68|14", "7:68|7:43|14", "7:43|7:35|21", "7:35|7:40|21", "7:40|7:39|21",
            "7:39|7:38|21", "7:38|7:37|21", "7:37|7:36|21", "7:36|7:17|21", "7:17|7:15|21", "7:15|7:14|21",
            "7:14|7:7|21", "7:7|7:8|21", "7:8|7:9|21", "7:9|7:2|21", "7:2|4:68|23", "4:68|4:66|11"
        })
        {
            var parts = segmentKey.Split('|');
            player.UsedSegments.Add(new SegmentKey(parts[0], parts[1], int.Parse(parts[2])));
        }

        var suggestion = EngineRouteSuggestion.Suggest(engine, player.Index, new RouteSuggestionOptions());
        WriteSuggestion(engine, suggestion);

        // All 8 dots this turn stay on thermous's own railroads; the only opponent fee is the final dot into Columbus.
        Assert.Equal(RouteSuggestionStatus.Success, suggestion.Status);
        Assert.All(suggestion.Segments.Take(8), segment => Assert.Equal(RailroadOwnershipCategory.Friendly, segment.OwnershipCategory));
        Assert.Single(suggestion.Segments, segment => segment.OwnershipCategory == RailroadOwnershipCategory.Unfriendly);
        Assert.Equal(12_000, suggestion.TotalCost);
    }

    [Fact]
    public void SuggestRoute_BonusOutOfBuffalo_LeavesTheOpponentsLineBeforeTheTurnEnds()
    {
        // thermous (Superchief) reached Buffalo on El Cheapo's NYC and PA (already paid this turn) and has a red-die
        // bonus of 4 toward Kansas City. Staying on El Cheapo's lines for the bonus means paying them $10,000 again
        // next turn; spending $1,000 to get onto B&O now keeps the next turn on the player's own railroads.
        var engine = CreateEngine(StandardGameOwners);
        var player = PlaceActivePlayer(engine, "thermous", "Buffalo", "Kansas City", LocomotiveType.Superchief, movementRemaining: 4);
        engine.CurrentTurn.DiceResult = new DiceResult([0, 0], 4);
        engine.CurrentTurn.RailroadsRiddenThisTurn.Add(engine.Railroads.First(railroad => railroad.ShortName == "NYC").Index);
        engine.CurrentTurn.RailroadsRiddenThisTurn.Add(engine.Railroads.First(railroad => railroad.ShortName == "PA").Index);

        var suggestion = EngineRouteSuggestion.Suggest(engine, player.Index, new RouteSuggestionOptions());
        WriteSuggestion(engine, suggestion);

        // The 4 bonus dots end on the player's own B&O, so no opponent is paid next turn: $1,000 now and $1,000 next turn.
        Assert.Equal(RouteSuggestionStatus.Success, suggestion.Status);
        Assert.Equal(RailroadOwnershipCategory.Friendly, suggestion.Segments[3].OwnershipCategory);
        Assert.All(suggestion.Segments.Skip(4), segment => Assert.Equal(RailroadOwnershipCategory.Friendly, segment.OwnershipCategory));
        Assert.Equal(2_000, suggestion.TotalCost);
    }

    [Fact]
    public void ApproachToChattanooga_GoesInOverPoopersLines_InsteadOfDetouringThroughChicago()
    {
        // Issue #95: thermous (Superchief) on its own UP in Wyoming, LA -> Chattanooga, rolled 6+1+(3). The way in
        // ends with 11 dots of Pooper's track, which a short roll next turn pays for twice. The suggestion used to
        // "lay up" on a 3-dot-longer route north through Chicago that only saved that risk at $1,000 a turn.
        var (engine, player) = PlaceGame4184Player("6:8", "Los Angeles", "Chattanooga", whiteDice: [6, 1], redDie: 3,
            usedSegments: ["7:43-7:68:24", "7:43-7:44:24", "7:33-7:44:24", "7:27-7:33:24", "7:26-7:27:24", "7:25-7:26:24", "7:24-7:25:24", "7:23-7:24:24", "6:61-7:23:24", "6:60-6:61:24", "6:58-6:60:24", "6:58-6:59:24", "6:28-6:59:24", "6:17-6:28:24", "6:14-6:17:24", "6:12-6:14:24", "6:12-6:8:24"]);
        var chicago = FindCityNode(engine, "Chicago");

        var route = engine.SuggestRoute();
        var suggestion = EngineRouteSuggestion.Suggest(engine, player.Index, new RouteSuggestionOptions());
        WriteRoute(engine, player, route);
        WriteSuggestion(engine, suggestion);

        Assert.NotEqual(true, engine.LastApproachDecision?.LayUp);
        Assert.Equal(FindCityNode(engine, "Chattanooga"), route.NodeIds[^1]);
        Assert.DoesNotContain(chicago, route.NodeIds);
        Assert.Equal(RouteSuggestionStatus.Success, suggestion.Status);
        Assert.NotEqual(true, suggestion.Approach?.LayUp);
        Assert.DoesNotContain(chicago, suggestion.NodeIds);

        // Both stay on thermous's own lines until close in, rather than riding 11 dots of Pooper's track where a short
        // roll next turn pays Pooper twice.
        Assert.True(CountOpponentDots(engine, player, route) <= 4);
        Assert.True(suggestion.Segments.Count(segment => segment.OwnershipCategory == RailroadOwnershipCategory.Unfriendly) <= 4);
    }

    [Fact]
    public void TripToPhoenix_TakesTheUnionPacificThroughLasVegas_InsteadOfLayingUp()
    {
        // Issue #96: thermous (Superchief) on its own UP east of Kansas City, Chattanooga -> Phoenix, rolled
        // 2+5+(2). Phoenix is 26 dots away, well beyond next turn, but the suggestion used to weigh a "lay-up" and
        // sent the player through Minneapolis: once the shared search budget ran out, getting off Phoenix after the
        // detour was priced at one fee instead of two.
        var (engine, player) = PlaceGame4184Player("5:66", "Chattanooga", "Phoenix", whiteDice: [2, 5], redDie: 2,
            usedSegments: ["2:42-4:15:8", "4:15-4:19:8", "4:19-4:21:8", "4:21-4:22:8", "4:22-4:36:26", "3:58-4:36:26", "3:56-3:58:26", "3:56-5:14:26", "5:14-5:16:26", "5:16-5:19:26", "5:19-5:20:26", "5:20-5:77:24", "5:66-5:77:24"]);
        var lasVegas = FindCityNode(engine, "Las Vegas");

        var route = engine.SuggestRoute();
        var suggestion = EngineRouteSuggestion.Suggest(engine, player.Index, new RouteSuggestionOptions());
        WriteRoute(engine, player, route);
        WriteSuggestion(engine, suggestion);

        Assert.False(engine.LastApproachDecision?.Evaluated ?? false);
        Assert.Contains(lasVegas, route.NodeIds);
        Assert.Equal(RouteSuggestionStatus.Success, suggestion.Status);
        Assert.False(suggestion.Approach?.Evaluated ?? false);
        Assert.Contains(lasVegas, suggestion.NodeIds);
    }

    [Fact]
    public void ApproachToNashville_LaysUpOnOwnTrack_InsteadOfPayingRatBastardTwice()
    {
        // Issue #130: thermous (Superchief) at Oklahoma City -> Nashville, rolled 1+6+(4). Only Rat Bastard's L&N
        // reaches Nashville. Going in rides 9 dots of his CRI&P and L&N on the red die, so there's no bonus out and
        // leaving next turn pays him again. Laying up on thermous's own track pays him once going in next turn, and
        // usually bonuses out. The suggestion used to go in, judging the $4,600 saved not worth the extra turn.
        var (engine, player) = PlaceGame3ccdPlayer("5:113", "Oklahoma City", "Nashville", whiteDice: [1, 6], redDie: 4);

        var route = engine.SuggestRoute();
        var suggestion = EngineRouteSuggestion.Suggest(engine, player.Index, new RouteSuggestionOptions());
        WriteRoute(engine, player, route);
        WriteSuggestion(engine, suggestion);

        Assert.True(engine.LastApproachDecision?.LayUp);
        Assert.Equal("Laying up saves a fee", engine.LastApproachDecision!.Reason);
        Assert.Equal(FindCityNode(engine, "Nashville"), route.NodeIds[^1]);
        // This turn's 11 dots stay off Rat Bastard's railroads.
        Assert.Equal(0, CountOpponentDots(engine, player, new Route(route.NodeIds.Take(12).ToList(), route.Segments.Take(11).ToList(), 0)));
        Assert.Equal(RouteSuggestionStatus.Success, suggestion.Status);
        Assert.True(suggestion.Approach?.LayUp);
    }

    [Fact]
    public void AlternativeRoutes_WhenTheRecommendationLaysUp_StayFriendlyIsTheRecommendation()
    {
        // The Nashville lay-up above: only Rat Bastard serves Nashville, and going in rides his railroads this roll.
        // The recommendation lays up, so Friendly (the lay-up) comes first as the recommendation, and going in on his
        // lines is offered after it.
        var (engine, player) = PlaceGame3ccdPlayer("5:113", "Oklahoma City", "Nashville", whiteDice: [1, 6], redDie: 4);
        var ratBastard = engine.Players.First(candidate => candidate.Name == "Rat Bastard");

        var suggestion = EngineRouteSuggestion.Suggest(engine, player.Index, new RouteSuggestionOptions());
        foreach (var alternative in suggestion.Alternatives)
        {
            output.WriteLine($"{alternative.Kind} {alternative.Label}{(alternative.IsRecommended ? " (recommended)" : string.Empty)}");
            WriteSuggestion(engine, alternative.Route);
        }

        Assert.True(suggestion.Approach?.LayUp);
        var stayFriendly = suggestion.Alternatives[0];
        Assert.Equal(AlternativeRouteKind.StayFriendly, stayFriendly.Kind);
        Assert.True(stayFriendly.IsRecommended);
        Assert.Equal(suggestion.NodeIds, stayFriendly.Route.NodeIds);
        Assert.Single(suggestion.Alternatives, alternative => alternative.IsRecommended);

        var viaRatBastard = Assert.Single(suggestion.Alternatives, alternative => alternative.ViaPlayerIndex == ratBastard.Index);
        Assert.Equal(AlternativeRouteKind.ViaPlayer, viaRatBastard.Kind);
        Assert.False(viaRatBastard.IsRecommended);
        Assert.Equal("Rat Bastard", viaRatBastard.Label);
        Assert.Contains(viaRatBastard.Route.Segments.Take(11), segment => segment.OwnershipCategory == RailroadOwnershipCategory.Unfriendly);
        Assert.Equal(FindCityNode(engine, "Nashville"), viaRatBastard.Route.NodeIds[^1]);

        // Direct keeps off opponents' track wherever it can, so it rides no more of it than any other way in.
        if (suggestion.Alternatives.FirstOrDefault(alternative => alternative.Kind == AlternativeRouteKind.Direct) is { } direct)
        {
            static int OpponentDots(RouteSuggestionResult route) => route.Segments.Count(segment => segment.OwnershipCategory == RailroadOwnershipCategory.Unfriendly);
            Assert.All(suggestion.Alternatives, alternative => Assert.True(OpponentDots(direct.Route) <= OpponentDots(alternative.Route)));
        }

        // Friendly, then Direct, then the routes via opponents.
        var kindOrder = suggestion.Alternatives.Select(alternative => (int)alternative.Kind).ToList();
        Assert.Equal(kindOrder.Order(), kindOrder);
    }

    [Fact]
    public void AlternativeRoutes_WhenThisRollStaysOnOwnRailroads_AreNotOffered()
    {
        // The Kansas City -> Columbus position above: only opponents serve Columbus, but this roll's 8 dots stay on
        // thermous's own railroads, so there's nothing to choose yet.
        var engine = CreateEngine(StandardGameOwners);
        var player = PlaceActivePlayer(engine, "thermous", "San Diego", "Columbus", LocomotiveType.Superchief, movementRemaining: 8);
        player.CurrentNodeId = "4:66";
        engine.CurrentTurn.DiceResult = new DiceResult([1, 2], 5);
        foreach (var segmentKey in new[]
        {
            "7:41|7:42|14", "7:42|7:68|14", "7:68|7:43|14", "7:43|7:35|21", "7:35|7:40|21", "7:40|7:39|21",
            "7:39|7:38|21", "7:38|7:37|21", "7:37|7:36|21", "7:36|7:17|21", "7:17|7:15|21", "7:15|7:14|21",
            "7:14|7:7|21", "7:7|7:8|21", "7:8|7:9|21", "7:9|7:2|21", "7:2|4:68|23", "4:68|4:66|11"
        })
        {
            var parts = segmentKey.Split('|');
            player.UsedSegments.Add(new SegmentKey(parts[0], parts[1], int.Parse(parts[2])));
        }

        var suggestion = EngineRouteSuggestion.Suggest(engine, player.Index, new RouteSuggestionOptions());

        Assert.Equal(RouteSuggestionStatus.Success, suggestion.Status);
        Assert.Empty(suggestion.Alternatives);
    }

    [Fact]
    public void AlternativeRoutes_WhenStartingOnAnOpponentsTrack_OfferWhichRailroadToLeaveOn()
    {
        // Issue #70's position: Connecto on thermous's UP, seven dots from its own SLSF, headed to Richmond. Starting on
        // an opponent's track, the move rides it this roll, so the ways off it are offered.
        var engine = CreateEngine(LateGameOwners);
        var player = PlaceActivePlayer(engine, "Connecto", "Sacramento", "Richmond", LocomotiveType.Superchief, movementRemaining: 7);
        player.CurrentNodeId = "6:8";
        var thermous = engine.Players.First(candidate => candidate.Name == "thermous");

        var suggestion = EngineRouteSuggestion.Suggest(engine, player.Index, new RouteSuggestionOptions());
        foreach (var alternative in suggestion.Alternatives)
        {
            output.WriteLine($"{alternative.Kind} {alternative.Label}{(alternative.IsRecommended ? " (recommended)" : string.Empty)}");
            WriteSuggestion(engine, alternative.Route);
        }

        Assert.Equal(RouteSuggestionStatus.Success, suggestion.Status);
        Assert.NotEmpty(suggestion.Alternatives);
        Assert.Contains(suggestion.Alternatives, alternative => alternative.ViaPlayerIndex == thermous.Index);
        Assert.Single(suggestion.Alternatives, alternative => alternative.IsRecommended);
    }

    [Fact]
    public void AlternativeRoutes_ForACityPickedFromTheMap_AreNotOffered()
    {
        var (engine, player) = PlaceGame3ccdPlayer("5:113", "Oklahoma City", "Nashville", whiteDice: [1, 6], redDie: 4);

        var suggestion = EngineRouteSuggestion.Suggest(engine, player.Index, new RouteSuggestionOptions { DestinationNodeId = FindCityNode(engine, "Nashville") });

        Assert.Empty(suggestion.Alternatives);
    }

    [Fact]
    public void FrontRunner_BeforeAnyoneHasAnnouncingCash_LevelCash_HasTheMostEarningPower()
    {
        // thermous and El Cheapo own 8 railroads each, Balenco 5. With cash level, the network decides.
        var engine = CreateEngine(StandardGameOwners);
        var pooper = engine.Players.First(candidate => candidate.Name == "Pooper");
        foreach (var candidate in engine.Players)
        {
            candidate.Cash = 60_000;
        }

        var frontRunner = engine.FindFrontRunner(pooper);

        var expected = engine.Players.Where(candidate => candidate != pooper).MaxBy(candidate => EarningPower(engine, candidate))!;
        Assert.Equal(expected.Index, frontRunner);
        Assert.NotEqual("Balenco", expected.Name);
    }

    [Fact]
    public void FrontRunner_BeforeAnyoneHasAnnouncingCash_AFarRicherPlayerWithASmallerNetworkLeads()
    {
        // Balenco has the smallest network but $240k against the others' $40k: nearly at announcing cash, so they're
        // the one to avoid paying, not whoever's network is slightly bigger.
        var engine = CreateEngine(StandardGameOwners);
        var pooper = engine.Players.First(candidate => candidate.Name == "Pooper");
        var balenco = engine.Players.First(candidate => candidate.Name == "Balenco");
        foreach (var candidate in engine.Players)
        {
            candidate.Cash = 40_000;
        }

        balenco.Cash = 240_000;
        Assert.True(engine.Players.Where(candidate => candidate != pooper && candidate != balenco).All(candidate => EarningPower(engine, candidate) > EarningPower(engine, balenco)));

        Assert.Equal(balenco.Index, engine.FindFrontRunner(pooper));
    }

    [Fact]
    public void FrontRunner_BeforeAnyoneHasAnnouncingCash_ACashPoorPlayerWithAFarBetterNetworkLeads()
    {
        // Issue #146: B'John has $3,500 but by far the best network (60% access against B'Jerr's 39% and B'umpus's 35%),
        // having spent his cash building it. He's the one closest to winning, though the others have more cash.
        int[] owners = [-1, 0, -1, -1, 0, -1, -1, 1, -1, 1, -1, 1, 3, 2, 0, -1, -1, 3, -1, 2, 2, 3, 3, 0, 2, 0, 1, 2, 0];
        var map = MapDefinition.Parse(File.ReadAllText(FindStandardMapPath())).Definition
            ?? throw new InvalidOperationException("The standard map could not be parsed.");
        var engine = new Boxcars.Engine.Domain.GameEngine(
            map,
            ["B'John", "Thermous", "B'Jerr", "B'umpus"],
            new FixedRandomProvider(),
            GameSettings.Default with { HomeCityChoice = false, HomeSwapping = false });
        foreach (var railroad in engine.Railroads.Where(railroad => owners[railroad.Index] >= 0))
        {
            railroad.Owner = engine.Players[owners[railroad.Index]];
            railroad.Owner.OwnedRailroads.Add(railroad);
        }

        int[] cash = [3_500, 33_500, 11_500, 14_000];
        foreach (var candidate in engine.Players)
        {
            candidate.Cash = cash[candidate.Index];
        }

        Assert.Equal(0, engine.FindFrontRunner(engine.Players[1]));
    }

    [Fact]
    public void FrontRunner_WithAnnouncingCash_IsTheRichest()
    {
        var engine = CreateEngine(StandardGameOwners);
        var pooper = engine.Players.First(candidate => candidate.Name == "Pooper");
        var balenco = engine.Players.First(candidate => candidate.Name == "Balenco");
        balenco.Cash = 260_000;
        engine.Players.First(candidate => candidate.Name == "thermous").Cash = 200_000;

        Assert.Equal(balenco.Index, engine.FindFrontRunner(pooper));
    }

    [Fact]
    public void FrontRunner_WithAnnouncingCash_OnlyCashCounts()
    {
        // Both have announcing cash and thermous has the bigger network, but Balenco has more cash.
        var engine = CreateEngine(StandardGameOwners);
        var pooper = engine.Players.First(candidate => candidate.Name == "Pooper");
        var thermous = engine.Players.First(candidate => candidate.Name == "thermous");
        var balenco = engine.Players.First(candidate => candidate.Name == "Balenco");
        balenco.Cash = 270_000;
        thermous.Cash = 255_000;
        Assert.True(EarningPower(engine, thermous) > EarningPower(engine, balenco));

        Assert.Equal(balenco.Index, engine.FindFrontRunner(pooper));
    }

    private static decimal EarningPower(Boxcars.Engine.Domain.GameEngine engine, Player player)
    {
        var owned = player.OwnedRailroads.Select(railroad => railroad.Index).ToHashSet();
        var coverage = engine.RoutePlanningCityCoverage;
        return coverage.Where(entry => entry.ServingRailroads.Overlaps(owned)).Sum(entry => entry.GlobalAccessPercentage)
            + 2 * coverage.Where(entry => entry.ServingRailroads.Count > 0 && entry.ServingRailroads.All(owned.Contains)).Sum(entry => entry.GlobalAccessPercentage);
    }

    // Railroad owners by index (player index) in game 3ccd9ee8, from issue #130 (all railroads sold). Index 0 is unused.
    private static readonly Dictionary<int, int> Game3ccdOwners = new()
    {
        [1] = 3, [2] = 1, [3] = 1, [4] = 2, [5] = 2, [6] = 2, [7] = 2, [8] = 2, [9] = 1, [10] = 1, [11] = 2, [12] = 2, [13] = 0, [14] = 2,
        [15] = 1, [16] = 3, [17] = 2, [18] = 1, [19] = 2, [20] = 1, [21] = 1, [22] = 2, [23] = 3, [24] = 1, [25] = 2, [26] = 1, [27] = 3, [28] = 2
    };

    private static (Boxcars.Engine.Domain.GameEngine Engine, Player Player) PlaceGame3ccdPlayer(
        string nodeId,
        string tripStartCityName,
        string destinationName,
        int[] whiteDice,
        int redDie)
    {
        var map = MapDefinition.Parse(File.ReadAllText(FindStandardMapPath())).Definition
            ?? throw new InvalidOperationException("The standard map could not be parsed.");
        var engine = new Boxcars.Engine.Domain.GameEngine(
            map,
            ["El Cheapo", "Pooper", "thermous", "Rat Bastard"],
            new FixedRandomProvider(),
            GameSettings.Default with { HomeCityChoice = false, HomeSwapping = false });
        foreach (var railroad in engine.Railroads)
        {
            if (Game3ccdOwners.TryGetValue(railroad.Index, out var ownerIndex))
            {
                var owner = engine.Players[ownerIndex];
                railroad.Owner = owner;
                owner.OwnedRailroads.Add(railroad);
            }
        }

        typeof(Boxcars.Engine.Domain.GameEngine).GetProperty(nameof(engine.AllRailroadsSold))!.SetValue(engine, true);

        var player = engine.Players[2];
        player.LocomotiveType = LocomotiveType.Superchief;
        player.CurrentNodeId = nodeId;
        player.CurrentCity = map.Cities.First(city => city.Name == tripStartCityName);
        player.TripOriginCity = player.CurrentCity;
        player.Destination = map.Cities.First(city => city.Name == destinationName);

        engine.CurrentTurn.ActivePlayer = player;
        engine.CurrentTurn.Phase = TurnPhase.Move;
        engine.CurrentTurn.DiceResult = new DiceResult(whiteDice, redDie);
        engine.CurrentTurn.MovementAllowance = whiteDice.Sum() + redDie;
        engine.CurrentTurn.MovementRemaining = whiteDice.Sum() + redDie;
        return (engine, player);
    }

    [Fact]
    public void ArrivalAtCharleston_BonusesOutBackToOwnTrack()
    {
        // thermous (Superchief) south of Baltimore, -> Charleston, rolled 5+5+(6). The way in is 2 dots of its N&W and
        // 6 of Connecto's ACL, within the white dice, and the red 6 rides the ACL back to the N&W junction. The bonus out
        // used to count a dot of the N&W too (7), so the board didn't show [BONUS OUT].
        var (engine, player) = PlaceGame4184Player("2:16", "Baltimore", "Charleston", whiteDice: [5, 5], redDie: 6,
            usedSegments: ["1:21-1:22:2", "1:22-2:5:8", "2:5-2:8:8", "2:16-2:8:8"]);
        // Since issues #95 and #96, thermous has bought railroad 22.
        var railroad22 = engine.Railroads.First(railroad => railroad.Index == 22);
        railroad22.Owner!.OwnedRailroads.Remove(railroad22);
        railroad22.Owner = player;
        player.OwnedRailroads.Add(railroad22);

        var route = engine.SuggestRoute();
        WriteRoute(engine, player, route);

        Assert.Equal(FindCityNode(engine, "Charleston"), route.NodeIds[^1]);
        Assert.Equal(8, route.Segments.Count);
        Assert.Equal(ArrivalBonus.GetsOff, engine.GetArrivalBonus(player.Index, route));
    }

    [Fact]
    public void LosAngelesToCharlotte_StaysOnOwnRailroadsUntilTheLastStretch()
    {
        // Issue #176: B'John (Superchief, all railroads sold) at Los Angeles, -> Charlotte, rolled 4+5+(6). Only B'Jerr's
        // SOU and SAL reach Charlotte. The route used to board the SOU at New Orleans and weave SOU, GM&O, SOU, ACL, SOU,
        // priced as one SOU fee in the second turn because every SOU dot fell in it on an average roll; a roll under
        // 13 pays B'Jerr again in the third. It should take its own SP and MP east and get onto B'Jerr's track once.
        int[] owners = [0, 2, 1, 2, 2, 3, 0, 0, 1, 1, 0, 2, 2, 0, 2, 3, 3, 3, 1, 1, 0, 0, 1, 1, 1, 0, 3, 2, 0];
        var (engine, player) = PlaceGame4184Player("7:36", "Butte", "Charlotte", whiteDice: [4, 5], redDie: 6,
            usedSegments:
            [
                "6:45-6:51:28", "6:44-6:45:28", "6:31-6:44:28", "6:31-6:32:28", "6:32-6:33:28", "6:33-6:34:28",
                "6:34-6:35:28", "6:35-6:36:28", "6:36-6:37:28", "6:37-6:70:28", "6:70-6:72:28", "6:72-6:73:28",
                "6:73-6:74:28", "6:74-6:75:28", "6:75-6:76:28", "6:76-7:60:25", "7:60-7:70:25", "7:61-7:70:25",
                "7:57-7:61:25", "7:51-7:57:25", "7:51-7:65:25", "7:65-7:66:21", "7:66-7:67:21", "7:48-7:67:21",
                "7:47-7:48:21", "7:46-7:47:21", "7:46-7:68:21", "7:43-7:68:21", "7:35-7:43:21", "7:35-7:40:21",
                "7:39-7:40:21", "7:38-7:39:21", "7:37-7:38:21", "7:36-7:37:21"
            ],
            owners);

        var route = engine.SuggestRoute();
        WriteRoute(engine, player, route);

        Assert.Equal(FindCityNode(engine, "Charlotte"), route.NodeIds[^1]);
        Assert.DoesNotContain(route.Segments, segment => segment.FromNodeId == FindCityNode(engine, "New Orleans"));
        // Once on B'Jerr's track it stays there into Charlotte.
        var firstOpponentDot = route.Segments.ToList().FindIndex(segment => engine.Railroads.First(railroad => railroad.Index == segment.RailroadIndex).Owner != player);
        Assert.Equal(route.Segments.Count - firstOpponentDot, CountOpponentDots(engine, player, route));
    }

    [Fact]
    public void BonusMoveFromChattanooga_RidesThePaidLineIntoMemphis()
    {
        // thermous (Superchief) just reached Chattanooga on Pooper's SOU and has a red 4 to bonus on toward Memphis.
        // The SOU runs 4 dots into Memphis, already paid for this turn, and Memphis has thermous's own IC and SLSF to
        // leave on. The suggestion used to stop a dot short on its own GM&O and finish next turn, because every dot on
        // an opponent's railroad weighed against the route even when riding it cost nothing.
        var (engine, player) = PlaceGame4184Player("2:42", "Chattanooga", "Memphis", whiteDice: [0, 0], redDie: 4, usedSegments: []);
        var railroad22 = engine.Railroads.First(railroad => railroad.Index == 22);
        railroad22.Owner!.OwnedRailroads.Remove(railroad22);
        railroad22.Owner = player;
        player.OwnedRailroads.Add(railroad22);
        engine.CurrentTurn.RailroadsRiddenThisTurn.UnionWith([24, 26, 8]);

        var route = engine.SuggestRoute();
        WriteRoute(engine, player, route);

        Assert.Equal(["4:15", "4:19", "4:21", "4:22"], route.NodeIds.Skip(1));
        Assert.All(route.Segments, segment => Assert.Equal(8, segment.RailroadIndex));
        Assert.Equal(0, route.TotalCost);
    }

    [Fact]
    public void DeclaredPlayerWhoCanGetHomeThisTurn_GoesHomeAndWins()
    {
        // thermous (Superchief, declared, $323,250) at Memphis, home Pittsburgh, rolled 6+2+(4). The cheapest way home is
        // 14 dots, mostly its own IC and NYC, so the suggestion laid up. An 11-dot way pays Pooper $11,000 and still leaves
        // $312,250, over the $300,000 to win.
        var (engine, player) = PlaceGame4184Player("4:22", "Memphis", "Pittsburgh", whiteDice: [6, 2], redDie: 4, usedSegments: []);
        var railroad22 = engine.Railroads.First(railroad => railroad.Index == 22);
        railroad22.Owner!.OwnedRailroads.Remove(railroad22);
        railroad22.Owner = player;
        player.OwnedRailroads.Add(railroad22);
        player.HomeCity = engine.MapDefinition.Cities.First(city => city.Name == "Pittsburgh");
        player.HasDeclared = true;
        player.Cash = 323_250;

        var route = engine.SuggestRoute();
        WriteRoute(engine, player, route);

        Assert.Equal(FindCityNode(engine, "Pittsburgh"), route.NodeIds[^1]);
        Assert.True(route.Segments.Count <= 12);
        Assert.True(player.Cash - route.TotalCost >= engine.Settings.WinningCash);
        Assert.Equal("Going in wins the game", engine.LastApproachDecision?.Reason);
    }

    [Fact]
    public void BrokePlayerWhoCanReachDallasThisTurn_GoesInOverAnOpponent_InsteadOfSellingARailroad()
    {
        // Game 8be6797e: Test 1 (Freight, $0) on the way from Los Angeles to Dallas, rolled 2+5. The cheapest way is 9
        // dots of public track, but its $1,000 this turn can't be paid, so Test 1 would sell a railroad. Six dots over
        // Test 2's T&P reach Dallas this turn, and the payout, collected before fees, covers the $6,000.
        var map = MapDefinition.Parse(File.ReadAllText(FindStandardMapPath())).Definition
            ?? throw new InvalidOperationException("The standard map could not be parsed.");
        var engine = new Boxcars.Engine.Domain.GameEngine(
            map,
            ["Test 1", "Test 2", "Pooper", "Balenco"],
            new FixedRandomProvider(),
            GameSettings.Default with { HomeCityChoice = false, HomeSwapping = false });
        foreach (var (ownerIndex, railroadIndices) in Game8be6Owners)
        {
            foreach (var railroad in engine.Railroads.Where(railroad => railroadIndices.Contains(railroad.Index)))
            {
                railroad.Owner = engine.Players[ownerIndex];
                engine.Players[ownerIndex].OwnedRailroads.Add(railroad);
            }
        }

        var player = engine.Players[0];
        player.LocomotiveType = LocomotiveType.Freight;
        player.Cash = 0;
        player.CurrentNodeId = "4:73";
        player.TripOriginCity = map.Cities.First(city => city.Name == "Los Angeles");
        player.Destination = map.Cities.First(city => city.Name == "Dallas");
        engine.CurrentTurn.ActivePlayer = player;
        engine.CurrentTurn.Phase = TurnPhase.Move;
        engine.CurrentTurn.DiceResult = new DiceResult([2, 5], null);
        engine.CurrentTurn.MovementAllowance = 7;
        engine.CurrentTurn.MovementRemaining = 7;

        var route = engine.SuggestRoute();
        WriteRoute(engine, player, route);

        Assert.Equal(FindCityNode(engine, "Dallas"), route.NodeIds[^1]);
        Assert.True(route.Segments.Count <= 7);
        Assert.Contains(route.Segments, segment => segment.RailroadIndex == 17);
    }

    // Railroad indices each player owned in game 8be6797e; the rest were still the bank's.
    private static readonly Dictionary<int, int[]> Game8be6Owners = new()
    {
        [0] = [4, 5, 6, 15, 22],
        [1] = [2, 17, 27],
        [2] = [3, 8, 10, 20, 25],
        [3] = [7, 9, 16, 19]
    };

    // Railroad owners by index (player index) in game 4184179d, from issues #95 and #96 (all railroads sold).
    [Fact]
    public void DeclaredOpponentBehindUsedTrack_IsNotChased_AndTheTripCarriesOn()
    {
        // Game 986cd0d8: Pooper, 2 dots from St. Louis, rolled 6+5+4 just after Balenco declared at 2:2, a dot Pooper
        // had already ridden through on this trip. With no way back to 2:2 on unused track the rover chase came back
        // empty, so the bot had no move and the game stopped.
        var (engine, player) = PlaceGame4184Player("3:24", "San Diego", "St. Louis", whiteDice: [6, 5], redDie: 4,
            usedSegments:
            [
                "7:41-7:42:14", "7:42-7:68:14", "7:43-7:68:14", "7:43-7:44:14", "7:34-7:44:14", "7:32-7:34:14",
                "7:31-7:32:14", "7:30-7:31:14", "7:29-7:30:14", "7:28-7:29:14", "7:18-7:28:14", "7:16-7:18:14",
                "7:11-7:16:14", "7:11-7:9:14", "7:2-7:9:21", "4:66-7:2:23", "4:65-4:66:23", "4:65-5:104:23",
                "5:103-5:104:23", "5:103-5:96:23", "5:88-5:96:23", "5:77-5:88:23", "5:20-5:77:23", "5:20-5:21:23",
                "5:21-5:22:23", "5:22-5:23:23", "5:10-5:23:23", "5:10-5:7:23", "3:45-5:7:23", "3:38-3:45:23",
                "3:28-3:38:5", "3:21-3:28:5", "3:18-3:21:5", "3:18-3:9:5", "3:8-3:9:5", "1:20-3:8:5",
                "1:20-1:24:5", "1:24-2:1:5", "2:1-2:2:5", "2:2-2:3:5", "2:3-2:4:5", "2:4-3:12:5",
                "3:12-3:15:5", "3:15-3:23:5", "3:23-3:24:5"
            ]);
        var declared = engine.Players[1];
        declared.CurrentNodeId = "2:2";
        declared.HasDeclared = true;

        var route = engine.SuggestRoute();
        WriteRoute(engine, player, route);

        Assert.NotEmpty(route.Segments);
        Assert.Equal(["3:32", "3:52"], route.NodeIds.Skip(1));
    }

    [Fact]
    public void TwoDeclaredOpponents_CatchesTheNearerThisTurn_ThenGoesOnThroughTheOther()
    {
        // Game 986cd0d8: thermous at Omaha (5:59) -> Pittsburgh rolled 5+1+5. Pooper has declared at Cincinnati (3:15),
        // 10 dots away, and Balenco further on at 2:2. The suggestion used to chase only Balenco, the first declared
        // seat, two turns away, and ran right past Pooper.
        var (engine, player) = PlaceGame4184Player("5:59", "San Diego", "Pittsburgh", whiteDice: [5, 1], redDie: 5,
            usedSegments:
            [
                "7:41-7:42:14", "7:42-7:68:14", "7:43-7:68:24", "7:43-7:44:24", "7:33-7:44:24", "7:27-7:33:24",
                "7:26-7:27:24", "7:25-7:26:24", "7:24-7:25:24", "7:23-7:24:24", "6:61-7:23:24", "6:60-6:61:24",
                "6:58-6:60:24", "6:58-6:59:24", "6:28-6:59:24", "6:17-6:28:24", "6:14-6:17:24", "6:12-6:14:24",
                "6:12-6:8:24", "5:63-6:8:24", "5:62-5:63:24", "5:62-5:68:24", "5:60-5:68:24", "5:59-5:60:24"
            ]);
        var balenco = engine.Players[1];
        balenco.CurrentNodeId = "2:2";
        balenco.HasDeclared = true;
        var pooper = engine.Players[3];
        pooper.CurrentNodeId = "3:15";
        pooper.HasDeclared = true;

        var route = engine.SuggestRoute();
        WriteRoute(engine, player, route);

        Assert.Equal([pooper, balenco], engine.GetPlayersRoveredBy(player.Index, route));
        Assert.Contains("3:15", route.NodeIds.Take(12));
        Assert.Equal("1:20", route.NodeIds[^1]);
    }

    [Fact]
    public void ApproachToRapidCity_LaysUpNorthOfDenver_InsteadOfPayingBalencoTwice()
    {
        // Issue #138: thermous (Superchief) at Omaha -> Rapid City, rolled 2+2+(6). Only Balenco's C&NW reaches Rapid
        // City; going in is 7 dots of it, past the white dice, so leaving pays him again. Thermous's CB&Q reaches 6:13,
        // north of Denver, in exactly 10 dots, 5 from Rapid City. The lay-up search kept one walk per dot and railroad,
        // and the walk that came round from the north reached 6:12 first, so the one through Denver was dropped and
        // 6:13 was never tried.
        var (engine, player) = PlaceGame4184Player("5:59", "Mobile", "Rapid City", whiteDice: [2, 2], redDie: 6,
            usedSegments: ["3:49-3:52:11", "3:48-3:49:11", "3:48-5:8:11", "5:8-5:9:11", "5:22-5:9:11", "5:22-5:58:11", "5:58-5:59:11"],
            owners: GameEa6bOwners);

        var route = engine.SuggestRoute();
        var suggestion = EngineRouteSuggestion.Suggest(engine, player.Index, new RouteSuggestionOptions());
        WriteRoute(engine, player, route);
        WriteSuggestion(engine, suggestion);

        Assert.True(engine.LastApproachDecision?.LayUp);
        Assert.Equal("6:13", engine.LastApproachDecision!.LayUpNodeId);
        Assert.Equal(FindCityNode(engine, "Rapid City"), route.NodeIds[^1]);
        // This turn's 10 dots stay on thermous's own track.
        Assert.Equal(0, CountOpponentDots(engine, player, new Route(route.NodeIds.Take(11).ToList(), route.Segments.Take(10).ToList(), 0)));
        Assert.True(suggestion.Approach?.LayUp);
    }

    // Railroad owners by index (player index) in game ea6bc7b8, from issue #138 (all railroads sold). Index 0 is unused.
    private static readonly int[] GameEa6bOwners = [0, 0, 1, 0, 0, 1, 1, 0, 2, 0, 2, 0, 0, 1, 1, 1, 2, 0, 2, 0, 2, 1, 0, 2, 1, 1, 0, 0, 0];

    private static readonly int[] Game4184Owners = [0, 0, 3, 3, 0, 1, 2, 2, 3, 1, 0, 3, 0, 3, 3, 0, 1, 2, 0, 0, 0, 1, 2, 2, 0, 0, 0, 3, 2];

    private static (Boxcars.Engine.Domain.GameEngine Engine, Player Player) PlaceGame4184Player(
        string nodeId,
        string tripStartCityName,
        string destinationName,
        int[] whiteDice,
        int redDie,
        IReadOnlyList<string> usedSegments,
        int[]? owners = null)
    {
        owners ??= Game4184Owners;
        var map = MapDefinition.Parse(File.ReadAllText(FindStandardMapPath())).Definition
            ?? throw new InvalidOperationException("The standard map could not be parsed.");
        var engine = new Boxcars.Engine.Domain.GameEngine(
            map,
            ["thermous", "Balenco", "Connecto", "Pooper"],
            new FixedRandomProvider(),
            GameSettings.Default with { HomeCityChoice = false, HomeSwapping = false });
        foreach (var railroad in engine.Railroads)
        {
            var owner = engine.Players[owners[railroad.Index]];
            railroad.Owner = owner;
            owner.OwnedRailroads.Add(railroad);
        }

        typeof(Boxcars.Engine.Domain.GameEngine).GetProperty(nameof(engine.AllRailroadsSold))!.SetValue(engine, true);

        var player = engine.Players[0];
        player.LocomotiveType = LocomotiveType.Superchief;
        player.CurrentNodeId = nodeId;
        player.TripOriginCity = map.Cities.First(city => city.Name == tripStartCityName);
        player.Destination = map.Cities.First(city => city.Name == destinationName);
        foreach (var segmentKey in usedSegments)
        {
            var separator = segmentKey.LastIndexOf(':');
            var nodes = segmentKey[..separator].Split('-');
            player.UsedSegments.Add(new SegmentKey(nodes[0], nodes[1], int.Parse(segmentKey[(separator + 1)..])));
        }

        engine.CurrentTurn.ActivePlayer = player;
        engine.CurrentTurn.Phase = TurnPhase.Move;
        engine.CurrentTurn.DiceResult = new DiceResult(whiteDice, redDie);
        engine.CurrentTurn.MovementAllowance = whiteDice.Sum() + redDie;
        engine.CurrentTurn.MovementRemaining = whiteDice.Sum() + redDie;
        return (engine, player);
    }

    private static RailroadOwnershipCategory ResolveOwnership(Boxcars.Engine.Domain.GameEngine engine, Player player, int railroadIndex)
    {
        var owner = engine.Railroads.First(railroad => railroad.Index == railroadIndex).Owner;
        return owner is null ? RailroadOwnershipCategory.Public
            : owner == player ? RailroadOwnershipCategory.Friendly
            : RailroadOwnershipCategory.Unfriendly;
    }

    private void WriteSuggestion(Boxcars.Engine.Domain.GameEngine engine, RouteSuggestionResult suggestion)
    {
        output.WriteLine($"{suggestion.Status} {suggestion.Message} {suggestion.Segments.Count} dots, cost {suggestion.TotalCost:N0}");
        foreach (var segment in suggestion.Segments)
        {
            output.WriteLine($"  {segment.FromNodeId}->{segment.ToNodeId} {engine.Railroads.First(railroad => railroad.Index == segment.RailroadIndex).ShortName} ({segment.OwnershipCategory})");
        }
    }

    // Owners in the game these positions come from (all railroads sold).
    private static readonly Dictionary<string, string[]> StandardGameOwners = new()
    {
        ["thermous"] = ["B&O", "SOU", "CB&Q", "T&P", "SP", "CRI&P", "WP", "GN"],
        ["Balenco"] = ["MP", "C&NW", "L&N", "UP", "SLSF"],
        ["El Cheapo"] = ["NYC", "PA", "B&M", "NYNH&H", "SAL", "N&W", "GM&O", "NP"],
        ["Pooper"] = ["C&O", "ACL", "RF&P", "IC", "AT&SF", "CMStP&P", "D&RGW"]
    };

    // Owners late in the game from issues #68-#70 (all railroads sold).
    private static readonly Dictionary<string, string[]> LateGameOwners = new()
    {
        ["thermous"] = ["NYC", "NYNH&H", "C&O", "CB&Q", "AT&SF", "CMStP&P", "GM&O", "UP", "WP", "NP"],
        ["Balenco"] = ["PA"],
        ["Connecto"] = ["B&M", "ACL", "SAL", "IC", "SP", "SLSF"],
        ["gjhill03"] = ["B&O", "SOU", "RF&P", "MP", "C&NW", "L&N", "T&P", "N&W", "D&RGW", "CRI&P", "GN"]
    };

    private void WriteRoute(Boxcars.Engine.Domain.GameEngine engine, Player player, Route route)
    {
        output.WriteLine($"{route.Segments.Count} dots, cost {route.TotalCost:N0}");
        var index = 0;
        while (index < route.Segments.Count)
        {
            var railroad = engine.Railroads.First(candidate => candidate.Index == route.Segments[index].RailroadIndex);
            var runEnd = index;
            while (runEnd < route.Segments.Count && route.Segments[runEnd].RailroadIndex == railroad.Index)
            {
                runEnd++;
            }

            var owner = railroad.Owner is null ? "bank" : railroad.Owner == player ? "own" : railroad.Owner.Name;
            output.WriteLine($"  {railroad.ShortName} ({owner}) x{runEnd - index}");
            index = runEnd;
        }
    }

    private static Boxcars.Engine.Domain.GameEngine CreateEngine(Dictionary<string, string[]> railroadsByOwner)
    {
        var map = MapDefinition.Parse(File.ReadAllText(FindStandardMapPath())).Definition
            ?? throw new InvalidOperationException("The standard map could not be parsed.");
        var engine = new Boxcars.Engine.Domain.GameEngine(
            map,
            railroadsByOwner.Keys.ToArray(),
            new FixedRandomProvider(),
            GameSettings.Default with { HomeCityChoice = false, HomeSwapping = false });

        foreach (var (ownerName, shortNames) in railroadsByOwner)
        {
            var owner = engine.Players.First(candidate => candidate.Name == ownerName);
            foreach (var shortName in shortNames)
            {
                var railroad = engine.Railroads.First(candidate => candidate.ShortName == shortName);
                railroad.Owner = owner;
                owner.OwnedRailroads.Add(railroad);
            }
        }

        // AllRailroadsSold has a private setter; every railroad is owned in these positions.
        typeof(Boxcars.Engine.Domain.GameEngine).GetProperty(nameof(engine.AllRailroadsSold))!.SetValue(engine, engine.Railroads.All(railroad => railroad.Owner is not null));
        return engine;
    }

    private static Player PlaceActivePlayer(
        Boxcars.Engine.Domain.GameEngine engine,
        string playerName,
        string cityName,
        string destinationName,
        LocomotiveType locomotiveType,
        int movementRemaining)
    {
        var player = engine.Players.First(candidate => candidate.Name == playerName);
        player.LocomotiveType = locomotiveType;
        player.CurrentCity = engine.MapDefinition.Cities.First(city => city.Name == cityName);
        player.CurrentNodeId = FindCityNode(engine, cityName);
        player.Destination = engine.MapDefinition.Cities.First(city => city.Name == destinationName);
        player.TripOriginCity = player.CurrentCity;

        engine.CurrentTurn.ActivePlayer = player;
        engine.CurrentTurn.Phase = TurnPhase.Move;
        engine.CurrentTurn.MovementRemaining = movementRemaining;
        return player;
    }

    private static string FindCityNode(Boxcars.Engine.Domain.GameEngine engine, string cityName)
    {
        var city = engine.MapDefinition.Cities.First(candidate => candidate.Name == cityName);
        var region = engine.MapDefinition.Regions.First(candidate => candidate.Code == city.RegionCode);
        return $"{region.Index}:{city.MapDotIndex}";
    }

    private static string FindStandardMapPath([CallerFilePath] string sourceFilePath = "")
    {
        // tests/Boxcars.Engine.Tests/Unit/<this file> -> src/Boxcars/U21MAP.RB3
        return Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceFilePath)!, "..", "..", "..", "src", "Boxcars", "U21MAP.RB3"));
    }
}

/// <summary>
/// Route planning tests that must not run in parallel: one of them sets the planner's shared time limit to zero.
/// </summary>
[CollectionDefinition(Name)]
public sealed class RoutePlanningCollection
{
    public const string Name = "Route planning";
}
