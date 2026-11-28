using Reeve.Contracts;
using Reeve.ContractsCodegen.Zod;

namespace Reeve.ContractsCodegen.Areas;

internal sealed class ConfigFlowArea : ContractArea
{
    private const string MayBeAbsent = "the backend does not always write it";

    private const string OneDiscriminant =
        "the submit answer is read by its one set discriminant; a body naming only that one is accepted";

    public override string Name => "configFlow";

    public override void Define(AreaBuilder area)
    {
        area.Response<ConfigFlowStartResponse>()
            .Response<ConfigFlowSubmitResponse>()
            .Response<ConfigFlowStepDto>()
            .Request<ConfigFlowStartRequest>()
            .Request<ConfigFlowSubmitRequest>();
        area.Member<ConfigFlowStepDto>(nameof(ConfigFlowStepDto.Description)).Optional(MayBeAbsent)
            .Member<ConfigFlowStepDto>(nameof(ConfigFlowStepDto.Fields)).Optional(MayBeAbsent)
            .Member<ConfigFlowStepDto>(nameof(ConfigFlowStepDto.OAuthAuthorizationUrl)).Optional(MayBeAbsent)
            .Member<ConfigFlowStepDto>(nameof(ConfigFlowStepDto.PollIntervalMs)).Optional(MayBeAbsent)
            .Member<ConfigFlowStepDto>(nameof(ConfigFlowStepDto.ClientValueKind)).Optional(MayBeAbsent)
            .Member<ConfigFlowStepDto>(nameof(ConfigFlowStepDto.ClientValueHints)).Optional(MayBeAbsent)
            .Member<ConfigFlowSubmitResponse>(nameof(ConfigFlowSubmitResponse.Step)).Optional(OneDiscriminant)
            .Member<ConfigFlowSubmitResponse>(nameof(ConfigFlowSubmitResponse.Done)).Optional(OneDiscriminant)
            .Member<ConfigFlowSubmitResponse>(nameof(ConfigFlowSubmitResponse.PluginInstanceId)).Optional(OneDiscriminant)
            .Member<ConfigFlowSubmitResponse>(nameof(ConfigFlowSubmitResponse.ActionResult)).Optional(OneDiscriminant)
            .Member<ConfigFlowSubmitResponse>(nameof(ConfigFlowSubmitResponse.Retry)).Optional(OneDiscriminant)
            .Member<ConfigFlowSubmitResponse>(nameof(ConfigFlowSubmitResponse.Error)).Optional(OneDiscriminant)
            .Member<ConfigFlowSubmitResponse>(nameof(ConfigFlowSubmitResponse.Message)).Optional(OneDiscriminant)
            .Member<ConfigFlowSubmitResponse>(nameof(ConfigFlowSubmitResponse.Poll)).Optional(OneDiscriminant)
            .Member<ConfigFlowSubmitResponse>(nameof(ConfigFlowSubmitResponse.PollIntervalMs)).Optional(OneDiscriminant)
            .Member<ConfigFlowSubmitResponse>(nameof(ConfigFlowSubmitResponse.StepId)).Optional(OneDiscriminant);
    }
}
