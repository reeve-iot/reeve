using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Reeve.Application.Abstractions;
using Reeve.Application.Authorization;
using Reeve.Application.Devices;
using Reeve.Application.Devices.ModelFindings;
using Reeve.Application.Utility;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Domain.Authorization;
using Reeve.Domain.Permissions;
using Reeve.Infrastructure.Persistence;
using Reeve.Infrastructure.Tests.Devices;
using Reeve.Infrastructure.Tests.Utility.Hours;
using Reeve.Infrastructure.Utility;
using Reeve.Infrastructure.Utility.Hours;
using DomainEntities = Reeve.Domain.Entities;

namespace Reeve.Infrastructure.Tests.Utility;

public sealed class HomeElectricityAgreementTests : IDisposable
{
    private static readonly Dictionary<char, double> Amounts = new()
    {
        ['M'] = 10, ['W'] = 2, ['G'] = 5, ['F'] = 3, ['C'] = 4, ['S'] = 6, ['P'] = 2,
    };

    private static readonly DateTimeOffset From = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly DateTimeOffset To = From.AddDays(1);

    private readonly ReeveDbContext _dbContext = new(new DbContextOptionsBuilder<ReeveDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .Options);

    private readonly Guid _userId = Guid.NewGuid();

    private readonly Dictionary<char, Guid> _devices = [];

    private readonly Dictionary<Guid, double> _used = [];

    private readonly HashSet<Guid> _silent = [];

    private readonly HashSet<Guid> _still = [];

    private readonly IDeviceService _deviceService = Substitute.For<IDeviceService>();

    private readonly ITariffEvaluationService _tariffs = Substitute.For<ITariffEvaluationService>();

    private int _meters;

    public HomeElectricityAgreementTests()
    {
        var permissionId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        _dbContext.Permissions.Add(new DomainEntities.Permission(permissionId, PermissionCodes.DevicesView, "Devices view", "View devices", true));
        _dbContext.Roles.Add(new DomainEntities.Role(roleId, "Viewer", "Viewer role", false));
        _dbContext.RolePermissions.Add(new DomainEntities.RolePermission(roleId, permissionId));
        _dbContext.Users.Add(new DomainEntities.User(_userId, $"u{_userId:N}", "User", null, DomainEntities.UserStatus.Active, false));
        _dbContext.UserRoles.Add(new DomainEntities.UserRole(_userId, roleId, DateTimeOffset.UnixEpoch));
        _dbContext.SaveChanges();
    }

    public void Dispose() => _dbContext.Dispose();

    [Theory]
    [InlineData("A garage", "M* W>M G", "MWGF", "", "", HomeElectricityBasis.MainMeters, 10, "M", "")]
    [InlineData("A garage marked too", "M* W>M G*", "MWGF", "", "", HomeElectricityBasis.MainMeters, 15, "GM", "")]
    [InlineData("A2 silent main", "M* W>M G", "MWGF", "M", "", HomeElectricityBasis.SubMeters, 2, "W", "M")]
    [InlineData("A2 silent main, garage marked", "M* W>M G*", "MWGF", "M", "", HomeElectricityBasis.SubMeters, 7, "GW", "M")]
    [InlineData("B forgotten parent", "M W G", "MWGF", "", "", HomeElectricityBasis.AllDevices, 20, "FGMW", "")]
    [InlineData("B marked", "M* W G*", "MWGF", "", "", HomeElectricityBasis.MainMeters, 15, "GM", "")]
    [InlineData("C only the washing machine", "W", "WFG", "", "", HomeElectricityBasis.AllDevices, 10, "FGW", "")]
    [InlineData("D whole-home meter and loose plugs", "M", "MWF", "", "", HomeElectricityBasis.AllDevices, 15, "FMW", "")]
    [InlineData("D marked", "M*", "MWF", "", "", HomeElectricityBasis.MainMeters, 10, "M", "")]
    [InlineData("E garage with a sub-meter", "M* W>M G* C>G", "MWGCF", "", "", HomeElectricityBasis.MainMeters, 15, "GM", "")]
    [InlineData("E2 silent garage", "M* W>M G* C>G", "MWGCF", "G", "", HomeElectricityBasis.SubMeters, 14, "CM", "G")]
    [InlineData("H three levels", "M* S>M P>S", "MSPF", "", "", HomeElectricityBasis.MainMeters, 10, "M", "")]
    [InlineData("H2 silent main", "M* S>M P>S", "MSPF", "M", "", HomeElectricityBasis.SubMeters, 6, "S", "M")]
    [InlineData("H3 two silent levels", "M* S>M P>S", "MSPF", "MS", "", HomeElectricityBasis.SubMeters, 2, "P", "M")]
    [InlineData("H4 silent main beside a loose plug", "M* W>M G", "MWGF", "MW", "", HomeElectricityBasis.AllDevices, 8, "FG", "M")]
    [InlineData("I excluded main", "Mx W>M", "MWF", "", "", HomeElectricityBasis.AllDevices, 15, "FMW", "")]
    [InlineData("I included and marked", "M* W>M", "MWF", "", "", HomeElectricityBasis.MainMeters, 10, "M", "")]
    [InlineData("J hidden main", "M* W>M G", "MWGF", "", "M", HomeElectricityBasis.AllDevices, 10, "FGW", "")]
    [InlineData("J hidden main, garage marked", "M* W>M G*", "MWGF", "", "M", HomeElectricityBasis.MainMeters, 5, "G", "")]
    [InlineData("K no meters", "", "WF", "", "", HomeElectricityBasis.AllDevices, 5, "FW", "")]
    [InlineData("N unmarked main with a sub-meter", "M W>M", "MWF", "", "", HomeElectricityBasis.AllDevices, 15, "FMW", "")]
    [InlineData("O silent supply with nothing behind it", "M* G*", "MGF", "G", "", HomeElectricityBasis.SubMeters, 10, "M", "G")]
    [InlineData("P only supply silent with nothing behind it", "M*", "MWF", "M", "", HomeElectricityBasis.AllDevices, 5, "FW", "M")]
    [InlineData("R excluded meter between a silent main and its plug", "M* S>Mx P>S", "MSP", "M", "", HomeElectricityBasis.SubMeters, 2, "P", "M")]
    public async Task EveryScreen_CountsTheSameHome(
        string home, string meters, string devices, string silent, string hidden, string basis, double total, string counted, string silentMeters)
    {
        await ArrangeAsync(meters, devices, silent, hidden);

        var use = await Aggregation().GetHomeUseAsync(_userId, From, To);
        var widget = await Aggregation().GetAggregationAsync(_userId, Request());
        var preview = await Preview().HistoricalPreviewAsync(_userId, await PreviewRequestAsync());
        var draw = (await Meters().GetMainMeterDevicesAsync(_userId)).Draw!;

        use.KilowattHours.Should().Be(total, home);
        use.Basis.Should().Be(basis, home);
        Letters(use.Counted).Should().Be(counted, home);
        Letters(use.SilentMains).Should().Be(silentMeters, home);

        widget.Rows.Should().ContainSingle(home).Which.Usage.Should().Be(total, home);
        widget.Scope.Basis.Should().Be(basis, home);
        Letters(widget.Scope.SilentMeters!).Should().Be(silentMeters, home);

        preview.TotalUsage.Should().Be(total, home);
        preview.Basis.Should().Be(basis, home);
        Letters(preview.SilentMeters!).Should().Be(silentMeters, home);

        draw.Basis.Should().Be(basis, home);
        draw.Readings.Select(reading => reading.DeviceId).Distinct().Where(id => !_silent.Contains(id)).Sum(id => _used[id])
            .Should().Be(total, home);
        Letters(draw.SilentMains).Should().Be(silentMeters, home);
    }

    [Fact]
    public async Task EveryScreen_CountsACounterThatDidNotMoveAsReadingNothing()
    {
        await ArrangeAsync("M* G*", "MGF", string.Empty, string.Empty);
        _still.Add(_devices['G']);
        _used[_devices['G']] = 0;

        var use = await Aggregation().GetHomeUseAsync(_userId, From, To);
        var widget = await Aggregation().GetAggregationAsync(_userId, Request());
        var preview = await Preview().HistoricalPreviewAsync(_userId, await PreviewRequestAsync());

        use.KilowattHours.Should().Be(10);
        use.Basis.Should().Be(HomeElectricityBasis.MainMeters);
        use.SilentMains.Should().BeEmpty();
        widget.Scope.Basis.Should().Be(HomeElectricityBasis.MainMeters);
        widget.Scope.SilentMeters.Should().BeEmpty();
        preview.Basis.Should().Be(HomeElectricityBasis.MainMeters);
        preview.TotalUsage.Should().Be(10);
    }

    [Fact]
    public async Task HomeUse_ReadsEveryMeterItMayViewOnce()
    {
        await ArrangeAsync("M* W>M G* C>G", "MWGC", "G", string.Empty);
        var reader = Readings();

        await new UtilityAggregationService(_dbContext, reader, _tariffs, Filter(), HomeConfigs.Default).GetHomeUseAsync(_userId, From, To);

        reader.Reads.Should().ContainSingle().Which.Select(meter => meter.Name).Should().BeEquivalentTo("M", "W", "G", "C");
    }

    [Fact]
    public async Task ASilentLookingMainMeterWhoseHistoryIsPending_IsNotSilentAndHasNoHomeFigure()
    {
        await ArrangeAsync("M* W>M", "MW", string.Empty, string.Empty);
        var main = await _dbContext.UtilityMeters.SingleAsync(meter => meter.Name == "M");
        var reader = Readings();
        reader.Uses[main.Id] = MeterUse.Pending(main.MeasurementKind, main.Unit);

        var use = await new UtilityAggregationService(_dbContext, reader, _tariffs, Filter(), HomeConfigs.Default)
            .GetHomeUseAsync(_userId, From, To);

        use.Basis.Should().Be(HomeElectricityBasis.MainMeters);
        use.SilentMains.Should().BeEmpty();
        use.KilowattHours.Should().BeNull();
        Letters(use.Counted).Should().Be("M");
    }

    [Fact]
    public async Task AMainPowerMeterInAUnitThatIsNoPowerUnit_CountsAsSilent()
    {
        await ArrangeAsync("M* W>M", "MW", string.Empty, string.Empty);
        var main = await _dbContext.UtilityMeters.SingleAsync(meter => meter.Name == "M");
        var reader = Readings();
        reader.Uses[main.Id] = Profiles.Read(
            DomainEntities.MeasurementKind.InstantaneousPower, "kW", From, To, To, [(From, 5)]);

        var use = await new UtilityAggregationService(_dbContext, reader, _tariffs, Filter(), HomeConfigs.Default)
            .GetHomeUseAsync(_userId, From, To);

        use.Basis.Should().Be(HomeElectricityBasis.SubMeters);
        Letters(use.SilentMains).Should().Be("M");
        Letters(use.Counted).Should().Be("W");
        use.KilowattHours.Should().Be(Amounts['W']);
    }

    [Theory]
    [InlineData(UtilityGroupBy.UtilityType)]
    [InlineData(UtilityGroupBy.Room)]
    public async Task Widget_RowsOfASilentMainsHome_AddUpToTheTotal(string groupBy)
    {
        await ArrangeAsync("M* W>M", "MW", "M", string.Empty);

        var widget = await Aggregation().GetAggregationAsync(_userId, Request() with { GroupBy = groupBy });

        var row = widget.Rows.Should().ContainSingle().Subject;
        row.Usage.Should().Be(2);
        (row.Children?.Sum(child => child.Usage) ?? row.Usage).Should().Be(2);
    }

    [Fact]
    public async Task Widget_RowsOfAnotherUtility_StillCountNothingBehindASilentMeter()
    {
        await ArrangeAsync("G*", "MWG", "M", string.Empty);
        var main = new DomainEntities.UtilityMeter(Guid.NewGuid(), "Water main", DomainEntities.UtilityType.Water, _devices['M'],
            "water", "m3", DomainEntities.MeasurementKind.CumulativeCounter, null, null, true, null, From);
        _dbContext.UtilityMeters.Add(main);
        _dbContext.UtilityMeters.Add(new DomainEntities.UtilityMeter(Guid.NewGuid(), "Tap", DomainEntities.UtilityType.Water, _devices['W'],
            "water", "m3", DomainEntities.MeasurementKind.CumulativeCounter, null, main.Id, true, null, From));
        await _dbContext.SaveChangesAsync();

        var widget = await Aggregation().GetAggregationAsync(
            _userId, Request() with { UtilityTypes = [UtilityType.Electricity, UtilityType.Water] });

        var water = widget.Rows.Should().ContainSingle(row => row.UtilityType == UtilityType.Water).Subject;
        water.Usage.Should().Be(0);
        water.Children!.Sum(child => child.Usage).Should().Be(0);
    }

    [Fact]
    public async Task Widget_OfAPeriodWithNothingMeasured_StillBearsTheFixedCostWithoutAnElectricityMeter()
    {
        await ArrangeAsync(string.Empty, "F", "F", string.Empty);
        var preview = await PreviewRequestAsync();
        _tariffs.Evaluate(default!, default, default, default!, default!, fixedCostOnly: true)
            .ReturnsForAnyArgs(new TariffEvaluationResult(0, 30, 30, []));

        var widget = await Aggregation().GetAggregationAsync(
            _userId, Request() with { TariffPlanId = preview.TariffPlanId, IncludeFixedCosts = true });

        widget.Rows.Should().ContainSingle().Which.EstimatedFixedCost.Should().Be(30);
        widget.EstimatedTotalCost.Should().Be(30);
    }

    [Theory]
    [InlineData("M* W>M G* C>G", "", 15, 6)]
    [InlineData("M* W>M G* C>G", "G", 10, 2)]
    [InlineData("M* S>M P>S", "S", 10, 2)]
    public async Task Coverage_IsOfEveryMeterMeasuringTheWholeSupplyThatReads(string meters, string silent, double supplied, double covered)
    {
        await ArrangeAsync(meters, new string(meters.Where(char.IsUpper).Distinct().ToArray()), silent, string.Empty);

        var scope = (await Aggregation().GetAggregationAsync(_userId, Request())).Scope;

        scope.ScopeKind.Should().Be(UtilityScopeKind.WholeHome);
        scope.MainMeterUsage.Should().Be(supplied);
        scope.SumOfChildrenUsage.Should().Be(covered);
    }

    [Theory]
    [InlineData("M W>M")]
    [InlineData("M* G")]
    public async Task Coverage_WithoutAMeterBehindAMarkedOne_IsNotClaimed(string meters)
    {
        await ArrangeAsync(meters, "MWG", string.Empty, string.Empty);

        var scope = (await Aggregation().GetAggregationAsync(_userId, Request())).Scope;

        scope.CoveragePercentage.Should().BeNull();
    }

    [Theory]
    [InlineData(10, 99, 10)]
    [InlineData(99, 10, 99)]
    public async Task TwoMarksOnOneMergedDevice_CountTheOlderMeter(double older, double newer, double total)
    {
        await ArrangeAsync("M* W>M", "MW", string.Empty, string.Empty);
        var device = _devices['M'];
        AddMeter(device, "sensor.energy_second", null, included: true, marked: true);
        await _dbContext.SaveChangesAsync();
        var values = new Dictionary<string, double> { ["sensor.energy"] = older, ["sensor.energy_second"] = newer };

        var use = await Aggregation(values).GetHomeUseAsync(_userId, From, To);
        var widget = await Aggregation(values).GetAggregationAsync(_userId, Request());

        use.KilowattHours.Should().Be(total);
        widget.Rows.Should().ContainSingle().Which.Usage.Should().Be(total);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Widget_ADeviceWithoutACounter_CountsEveryEnergyMeterAndLeavesItsPowerMeterOut(bool behindASilentSupply)
    {
        await ArrangeAsync(behindASilentSupply ? "M*" : string.Empty, "MW", behindASilentSupply ? "M" : string.Empty, string.Empty);
        var device = _devices['W'];
        _dbContext.DeviceCapabilities.RemoveRange(_dbContext.DeviceCapabilities.Where(c => c.LogicalDeviceId == device));
        var parent = behindASilentSupply ? (await _dbContext.UtilityMeters.SingleAsync()).Id : (Guid?)null;
        AddMeter(device, "phase_1", parent, included: true, marked: false);
        AddMeter(device, "phase_2", parent, included: true, marked: false);
        if (!behindASilentSupply)
        {
            _dbContext.UtilityMeters.Add(new DomainEntities.UtilityMeter(Guid.NewGuid(), "Power", DomainEntities.UtilityType.Electricity, device,
                "load", "W", DomainEntities.MeasurementKind.InstantaneousPower, null, null, true, null, From));
            _dbContext.DeviceCapabilities.RemoveRange(_dbContext.DeviceCapabilities.Where(c => c.LogicalDeviceId == _devices['M']));
        }

        await _dbContext.SaveChangesAsync();

        var use = await Aggregation().GetHomeUseAsync(_userId, From, To);

        use.KilowattHours.Should().Be(4);
    }

    [Theory]
    [InlineData(UtilityGroupBy.Room)]
    [InlineData(UtilityGroupBy.Meter)]
    [InlineData(UtilityGroupBy.Device)]
    public async Task Widget_GroupedOtherwise_KeepsEachRowsOwnUseBesideTheHomesTotal(string groupBy)
    {
        await ArrangeAsync("M* W>M G", "MWGF", string.Empty, string.Empty);

        var widget = await Aggregation().GetAggregationAsync(_userId, Request() with { GroupBy = groupBy });

        widget.Rows.Sum(row => row.Usage).Should().Be(groupBy == UtilityGroupBy.Room ? 15 : 17);
        widget.Rows.Should().NotContain(row => row.Usage == 3, "a device without a meter has no row beside a marked meter");
    }

    [Fact]
    public async Task Widget_WithNoMeterAtAll_ListsEveryDeviceItAdds()
    {
        await ArrangeAsync(string.Empty, "WF", string.Empty, string.Empty);

        var widget = await Aggregation().GetAggregationAsync(_userId, Request() with { GroupBy = UtilityGroupBy.Meter });

        widget.Rows.Select(row => (row.DisplayName, row.Usage)).Should().BeEquivalentTo([("F", 3d), ("W", 2d)]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Widget_WithAChosenScope_DoesNotFollowTheHomeRule(bool byMeter)
    {
        await ArrangeAsync("M* W>M G", "MWGF", string.Empty, string.Empty);
        var garage = await _dbContext.UtilityMeters.SingleAsync(meter => meter.Name == "G");

        var widget = await Aggregation().GetAggregationAsync(_userId, byMeter
            ? Request() with { MeterIds = [garage.Id] }
            : Request() with { DeviceIds = [garage.SourceDeviceId] });

        widget.Rows.Should().ContainSingle().Which.Usage.Should().Be(5);
        widget.Scope.Basis.Should().BeNull();
    }

    [Fact]
    public async Task HomeUse_CountsTheMarkedMeterWhateverTheCallersAccessWindow()
    {
        await ArrangeAsync("M* W>M", "MW", string.Empty, string.Empty);
        _dbContext.DeviceAccessTimeWindows.Add(new DomainEntities.DeviceAccessTimeWindow(
            Guid.NewGuid(), _userId, _devices['M'], DayOfWeek.Sunday, new TimeOnly(0, 0), new TimeOnly(0, 1)));
        await _dbContext.SaveChangesAsync();

        var use = await Aggregation().GetHomeUseAsync(_userId, From, To);

        use.KilowattHours.Should().Be(10);
        Letters(use.Counted).Should().Be("M");
    }

    [Fact]
    public async Task HomeUse_WithNothingMeasured_HasNoFigure()
    {
        await ArrangeAsync("M*", "M", "M", string.Empty);

        var use = await Aggregation().GetHomeUseAsync(_userId, From, To);

        use.KilowattHours.Should().BeNull();
        use.Counted.Should().BeEmpty();
    }

    [Fact]
    public async Task ADeviceFilteredToken_NarrowsTheHomeSummaryButNotTheTotalsOfTheWidgetAndThePreview()
    {
        await ArrangeAsync("M* W>M", "MW", string.Empty, string.Empty);
        var filter = TokenCovering('W');

        var use = await Aggregation(filter: filter).GetHomeUseAsync(_userId, From, To);
        var widget = await Aggregation(filter: filter).GetAggregationAsync(_userId, Request());
        var preview = await Preview(filter).HistoricalPreviewAsync(_userId, await PreviewRequestAsync());

        use.KilowattHours.Should().Be(2);
        use.SilentMains.Should().BeEmpty();
        Letters(use.Counted).Should().Be("W");
        widget.Rows.Should().ContainSingle().Which.Usage.Should().Be(10);
        preview.TotalUsage.Should().Be(10);
    }

    [Fact]
    public async Task ADeviceFilteredToken_IsNotToldTheNameOfASilentMarkedDevice()
    {
        await ArrangeAsync("M* W>M", "MW", "M", string.Empty);
        var filter = TokenCovering('W');

        var widget = await Aggregation(filter: filter).GetAggregationAsync(_userId, Request());
        var preview = await Preview(filter).HistoricalPreviewAsync(_userId, await PreviewRequestAsync());

        widget.Scope.Basis.Should().Be(HomeElectricityBasis.SubMeters);
        widget.Scope.SilentMeters.Should().BeEmpty();
        preview.SilentMeters.Should().BeEmpty();
    }

    [Fact]
    public async Task ADeviceFilteredToken_IsNotToldTheNameOfAnUnmeteredDeviceInTheApproximateSum()
    {
        await ArrangeAsync("W", "WF", string.Empty, string.Empty);

        var widget = await Aggregation(filter: TokenCovering('W'))
            .GetAggregationAsync(_userId, Request() with { GroupBy = UtilityGroupBy.Meter });

        widget.Rows.Sum(row => row.Usage).Should().Be(5);
        widget.Rows.Select(row => row.DisplayName).Should().BeEquivalentTo(["W", $"Device {_devices['F']}"]);
    }

    private UtilityDeviceAccessFilter TokenCovering(char letter)
    {
        var principal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("pat"));
        var accessor = Substitute.For<ICurrentUserAccessor>();
        accessor.Principal.Returns(principal);
        var authorization = Substitute.For<IAuthorizationService>();
        authorization.FilterDevicesWithinPatScopeAsync(principal, Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<IReadOnlySet<Guid>>(
                call.Arg<IReadOnlyCollection<Guid>>().Where(id => id == _devices[letter]).ToHashSet()));
        return new UtilityDeviceAccessFilter(TestAccessContexts.Create(_dbContext, authorization, accessor));
    }

    private static string Letters(IEnumerable<NamedDevice> devices) => string.Concat(devices.Select(device => device.DeviceName).Order());

    private async Task ArrangeAsync(string meters, string devices, string silent, string hidden)
    {
        foreach (var letter in devices)
        {
            var id = Guid.NewGuid();
            _devices[letter] = id;
            _used[id] = Amounts[letter];
            var source = new DomainEntities.DeviceSource(Guid.NewGuid(), $"ext-{id:N}", "Sensor", "1.0", From);
            _dbContext.LogicalDevices.Add(new DomainEntities.LogicalDevice(id, "Sensor", letter.ToString(), roomId: null, source, From));
            _dbContext.DeviceCapabilities.Add(new DomainEntities.DeviceCapability(Guid.NewGuid(), id, "sensor.power", "Power", false, "watt"));
            _dbContext.DeviceCapabilities.Add(new DomainEntities.DeviceCapability(Guid.NewGuid(), id, "sensor.energy", "Energy", false, "watt_hour"));
        }

        var specs = meters.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var ids = new Dictionary<char, Guid>();
        foreach (var spec in specs)
        {
            Guid? parent = spec.Length > 2 && spec[1] == '>' ? ids[spec[2]] : null;
            ids[spec[0]] = AddMeter(_devices[spec[0]], "sensor.energy", parent, !spec.EndsWith('x'), spec.EndsWith('*'), spec[0].ToString());
        }

        foreach (var letter in silent)
        {
            _silent.Add(_devices[letter]);
        }

        foreach (var letter in hidden)
        {
            _dbContext.DeviceAccessOverrides.Add(new DomainEntities.DeviceAccessOverride(
                _userId, _devices[letter], DomainEntities.DeviceAccessOverrideMode.Hidden, DateTimeOffset.UnixEpoch));
        }

        await _dbContext.SaveChangesAsync();
        _deviceService.GetTypedDevicesBulkAsync(default, default!, default).ReturnsForAnyArgs(call =>
            call.Arg<IReadOnlyCollection<Guid>>().Select(Live).ToArray());
    }

    private Guid AddMeter(Guid device, string property, Guid? parent, bool included, bool marked, string name = "Second")
    {
        var meter = new DomainEntities.UtilityMeter(Guid.NewGuid(), name, DomainEntities.UtilityType.Electricity, device, property, "kWh",
            DomainEntities.MeasurementKind.CumulativeCounter, null, parent, included, null, From.AddMinutes(_meters++), marked);
        _dbContext.UtilityMeters.Add(meter);
        return meter.Id;
    }

    private TypedDeviceDetailResponse Live(Guid device) =>
        new(device, "ext", "Device", "Sensor", _silent.Contains(device) ? "Offline" : "Online", null, null, null, null, null, null, null,
            "fresh", null, false, [], new EffectiveDeviceAccessResponse(device, true, false, "RolePermissions", null, false, true), [], [],
            CanonicalState: new Dictionary<string, CanonicalCapabilityStateValue?>
            {
                ["sensor.power"] = new(CapabilityKind.Number, Number: _used[device]),
            });

    private UtilityAggregationService Aggregation(
        Dictionary<string, double>? values = null, UtilityDeviceAccessFilter? filter = null) =>
        new(_dbContext, Readings(values), _tariffs, filter ?? Filter(), HomeConfigs.Default);

    private UtilityPreviewService Preview(UtilityDeviceAccessFilter? filter = null) =>
        new(_dbContext, _tariffs, Readings(), new FormulaEngine(), filter ?? Filter());

    private UtilityDeviceAccessFilter Filter() =>
        new(TestAccessContexts.Create(_dbContext, Substitute.For<IAuthorizationService>()));

    private UtilityMeterService Meters()
    {
        var clock = Substitute.For<ISystemClock>();
        clock.UtcNow.Returns(From);
        return new UtilityMeterService(_dbContext, clock, TestAccessContexts.Create(_dbContext, Substitute.For<IAuthorizationService>()),
            Substitute.For<IDeviceModelRevalidator>(), Substitute.For<IMeterSourceWriteGuard>(), _deviceService);
    }

    private static UtilityAggregationRequest Request() =>
        new([UtilityType.Electricity], null, null, null, null, From, To, string.Empty, UtilityGroupBy.UtilityType, false);

    private async Task<HistoricalSensorPreviewRequest> PreviewRequestAsync()
    {
        var plan = new DomainEntities.TariffPlan(Guid.NewGuid(), "Plan", DomainEntities.UtilityType.Electricity, "EUR", null, null, 1,
            DomainEntities.TariffMode.SimpleComponents, From);
        _dbContext.TariffPlans.Add(plan);
        await _dbContext.SaveChangesAsync();
        _tariffs.Evaluate(default!, default, default, default!, default!).ReturnsForAnyArgs(new TariffEvaluationResult(0, 0, 0, []));
        return new HistoricalSensorPreviewRequest(null, null, null, true, From, To, plan.Id);
    }

    private FakeMeterUseReader Readings(Dictionary<string, double>? values = null) => new()
    {
        Otherwise = meter => _silent.Contains(meter.SourceDeviceId)
            ? Profiles.Points(meter)
            : Profiles.Points(meter, (From, _still.Contains(meter.SourceDeviceId)
                ? 0
                : values?.GetValueOrDefault(meter.SourceProperty) ?? _used[meter.SourceDeviceId])),
    };
}
