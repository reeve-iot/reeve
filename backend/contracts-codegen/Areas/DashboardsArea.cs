using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.ContractsCodegen.Zod;

namespace Reeve.ContractsCodegen.Areas;

internal sealed class DashboardsArea : ContractArea
{
    private const string WireFixtures = "recorded wire fixtures omit it, so the schema tolerates its absence";
    private const string MayBeAbsent = "the backend does not always write it";
    private const string OlderBackend = "a backend older than the frontend does not write it, and its absence means no verdict";

    public override string Name => "dashboards";

    public override void Define(AreaBuilder area)
    {
        area.Response<UserDashboardResponse>()
            .Response<SharedDashboardResponse>()
            .Response<UserTabEntryResponse>()
            .Request<CreateUserDashboardRequest>()
            .Request<UpdateUserDashboardRequest>()
            .Request<CreateSharedDashboardRequest>()
            .Request<UpdateSharedDashboardRequest>()
            .Request<UpdateTabConfigRequest>()
            .Request<PinSharedDashboardRequest>();
        area.Member<UserTabEntryResponse>(nameof(UserTabEntryResponse.DashboardType)).Constants(typeof(DashboardType))
            .Member<TabEntryDto>(nameof(TabEntryDto.DashboardType)).Constants(typeof(DashboardType))
            .Member<UserDashboardResponse>(nameof(UserDashboardResponse.MissingReferences)).Optional(WireFixtures)
            .Member<SharedDashboardResponse>(nameof(SharedDashboardResponse.MissingReferences)).Optional(WireFixtures);

        area.Request<HistoricalChartRequest>()
            .Request<StatisticsRequest>()
            .Response<HistoricalChartResponse>()
            .Response<StatisticsResponse>()
            .Response<NumericDevicePropertyResponse>()
            .HandWritten<CapabilityRole>("./canonicalDevices", "capabilityRoleSchema");
        area.Member<ChartSeriesResult>(nameof(ChartSeriesResult.Interpolation)).Constants(typeof(ChartInterpolation)).Optional(WireFixtures)
            .Member<ChartSeriesResult>(nameof(ChartSeriesResult.DisplayName)).Optional(WireFixtures)
            .Member<ChartSeriesResult>(nameof(ChartSeriesResult.CarryIn)).Optional(WireFixtures)
            .Member<ChartSeriesResult>(nameof(ChartSeriesResult.HeldUntilUtc)).Optional(WireFixtures)
            .Member<ChartSeriesResult>(nameof(ChartSeriesResult.Use)).Optional(WireFixtures)
            .Member<StatisticsRowResult>(nameof(StatisticsRowResult.DisplayName)).Optional(WireFixtures)
            .Member<StatisticsRowResult>(nameof(StatisticsRowResult.Use)).Optional(WireFixtures)
            .Member<NumericDevicePropertyResponse>(nameof(NumericDevicePropertyResponse.Role)).Optional(WireFixtures);

        area.Response<UserPreferencesResponse>()
            .Request<UpdateUserPreferencesRequest>();

        area.Response<ResourceIndexDto>()
            .Request<AddResourceIndexRequest>()
            .Request<UpdateResourceIndexRequest>();

        area.Response<WidgetRepositoryDto>()
            .Request<AddWidgetRepositoryRequest>()
            .Request<UpdateWidgetRepositoryRequest>()
            .Response<WidgetSummaryDto>()
            .Response<WidgetDetailsDto>()
            .Response<WidgetInstallationDto>()
            .Response<WidgetUpdateAvailableDto>()
            .Response<WidgetPreviewSessionDto>()
            .Response<WidgetGalleryPageDto>()
            .Response<WidgetGalleryDetailDto>()
            .Response<WidgetGalleryUpdateCheckDto>()
            .Response<WidgetGalleryInstalledDto>()
            .Response<InstalledWidgetChoiceDto>()
            .Response<InstalledWidgetCompatibilityDto>();
        area.Member<WidgetSummaryDto>(nameof(WidgetSummaryDto.SdkCompatibility)).Optional(OlderBackend)
            .Member<WidgetDetailsDto>(nameof(WidgetDetailsDto.SdkCompatibility)).Optional(OlderBackend)
            .Member<WidgetGalleryItemDto>(nameof(WidgetGalleryItemDto.SdkCompatibility)).Optional(OlderBackend)
            .Member<WidgetGalleryDetailDto>(nameof(WidgetGalleryDetailDto.SdkCompatibility)).Optional(OlderBackend)
            .Member<WidgetGalleryUpdateCheckDto>(nameof(WidgetGalleryUpdateCheckDto.SdkCompatibility)).Optional(OlderBackend)
            .Member<WidgetGalleryInstalledDto>(nameof(WidgetGalleryInstalledDto.SdkCompatibility)).Optional(OlderBackend)
            .Member<InstalledWidgetChoiceDto>(nameof(InstalledWidgetChoiceDto.SdkCompatibility)).Optional(OlderBackend);

        area.Response<UtilityMeterResponse>()
            .Request<CreateUtilityMeterRequest>()
            .Request<UpdateUtilityMeterRequest>()
            .Response<AvailableMeterPropertyResponse>()
            .Response<MainMeterDevicesResponse>()
            .Response<MainMeterDevice>()
            .Response<HomeElectricityCount>()
            .Response<HomeUseResponse>()
            .Response<CountedReading>()
            .Response<NamedDevice>()
            .Response<TariffPlanResponse>()
            .Response<TariffPlanSummaryResponse>()
            .Request<CreateTariffPlanRequest>()
            .Request<UpdateTariffPlanRequest>()
            .Request<UpsertTariffVariableRequest>()
            .Request<UpsertTariffFormulaRequest>()
            .Request<ValidateFormulaRequest>()
            .Response<ValidateFormulaResponse>()
            .Response<ParseFormulaVariablesResponse>()
            .Request<UpsertTariffComponentRequest>()
            .Request<UpsertScheduledCoefficientRuleRequest>()
            .Request<ManualFormulaPreviewRequest>()
            .Response<ManualFormulaPreviewResponse>()
            .Request<HistoricalSensorPreviewRequest>()
            .Response<HistoricalSensorPreviewResponse>()
            .Request<UtilityAggregationRequest>()
            .Response<UtilityAggregationResponse>();
        area.Member<UtilityMeterResponse>(nameof(UtilityMeterResponse.UtilityType)).Constants(typeof(UtilityType))
            .Member<UtilityMeterResponse>(nameof(UtilityMeterResponse.MeasurementKind)).Constants(typeof(MeasurementKind))
            .Member<CreateUtilityMeterRequest>(nameof(CreateUtilityMeterRequest.UtilityType)).Constants(typeof(UtilityType))
            .Member<CreateUtilityMeterRequest>(nameof(CreateUtilityMeterRequest.MeasurementKind)).Constants(typeof(MeasurementKind))
            .Member<UpdateUtilityMeterRequest>(nameof(UpdateUtilityMeterRequest.UtilityType)).Constants(typeof(UtilityType))
            .Member<UpdateUtilityMeterRequest>(nameof(UpdateUtilityMeterRequest.MeasurementKind)).Constants(typeof(MeasurementKind))
            .Member<TariffPlanResponse>(nameof(TariffPlanResponse.UtilityType)).Constants(typeof(UtilityType))
            .Member<TariffPlanResponse>(nameof(TariffPlanResponse.Mode)).Constants(typeof(TariffMode))
            .Member<TariffPlanSummaryResponse>(nameof(TariffPlanSummaryResponse.UtilityType)).Constants(typeof(UtilityType))
            .Member<TariffPlanSummaryResponse>(nameof(TariffPlanSummaryResponse.Mode)).Constants(typeof(TariffMode))
            .Member<CreateTariffPlanRequest>(nameof(CreateTariffPlanRequest.UtilityType)).Constants(typeof(UtilityType))
            .Member<CreateTariffPlanRequest>(nameof(CreateTariffPlanRequest.Mode)).Constants(typeof(TariffMode))
            .Member<UpdateTariffPlanRequest>(nameof(UpdateTariffPlanRequest.UtilityType)).Constants(typeof(UtilityType))
            .Member<UpdateTariffPlanRequest>(nameof(UpdateTariffPlanRequest.Mode)).Constants(typeof(TariffMode))
            .Member<TariffVariableResponse>(nameof(TariffVariableResponse.Kind)).Constants(typeof(VariableKind))
            .Member<UpsertTariffVariableRequest>(nameof(UpsertTariffVariableRequest.Kind)).Constants(typeof(VariableKind))
            .Member<TariffComponentResponse>(nameof(TariffComponentResponse.ComponentType)).Constants(typeof(ComponentType))
            .Member<UpsertTariffComponentRequest>(nameof(UpsertTariffComponentRequest.ComponentType)).Constants(typeof(ComponentType))
            .Member<UtilityAggregationRequest>(nameof(UtilityAggregationRequest.UtilityTypes)).Constants(typeof(UtilityType))
            .Member<UtilityAggregationRequest>(nameof(UtilityAggregationRequest.Granularity)).Constants(typeof(UtilityGranularity))
            .Member<UtilityAggregationRequest>(nameof(UtilityAggregationRequest.GroupBy)).Constants(typeof(UtilityGroupBy))
            .Member<UtilityAggregationRow>(nameof(UtilityAggregationRow.UtilityType)).Constants(typeof(UtilityType))
            .Member<UtilityScopeInfo>(nameof(UtilityScopeInfo.ScopeKind)).Constants(typeof(UtilityScopeKind))
            .Member<HomeElectricityCount>(nameof(HomeElectricityCount.Basis)).Constants(typeof(HomeElectricityBasis))
            .Member<HomeUseResponse>(nameof(HomeUseResponse.Basis)).Constants(typeof(HomeElectricityBasis))
            .Member<UtilityScopeInfo>(nameof(UtilityScopeInfo.Basis)).Constants(typeof(HomeElectricityBasis))
            .Member<HistoricalSensorPreviewResponse>(nameof(HistoricalSensorPreviewResponse.Basis)).Constants(typeof(HomeElectricityBasis))
            .Member<UtilityScopeInfo>(nameof(UtilityScopeInfo.Basis)).Optional(MayBeAbsent)
            .Member<UtilityScopeInfo>(nameof(UtilityScopeInfo.SilentMeters)).Optional(MayBeAbsent)
            .Member<HistoricalSensorPreviewResponse>(nameof(HistoricalSensorPreviewResponse.Basis)).Optional(MayBeAbsent)
            .Member<HistoricalSensorPreviewResponse>(nameof(HistoricalSensorPreviewResponse.SilentMeters)).Optional(MayBeAbsent)
            .Member<UtilityAggregationRow>(nameof(UtilityAggregationRow.Children)).Optional(WireFixtures)
            .Member<UtilityAggregationResponse>(nameof(UtilityAggregationResponse.EstimatedTotalCost)).Optional(MayBeAbsent)
            .Member<UtilityAggregationResponse>(nameof(UtilityAggregationResponse.HistoryPending)).Optional(MayBeAbsent);
    }
}
