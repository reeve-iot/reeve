using System.ComponentModel.DataAnnotations;
using System.Text.RegularExpressions;
using ContractsCodegen.Tests.Fixtures;
using AwesomeAssertions;
using Reeve.ContractsCodegen.Zod;

namespace ContractsCodegen.Tests;

public sealed partial class ZodGeneratorTests
{
    private const string Area = "fixture";
    private const string AreaPath = "frontend/src/contracts/generated/fixture.ts";

    [Fact]
    public void A_record_becomes_a_plain_object_in_member_order()
    {
        var file = Generate(a => a.Response<Leaf>().Response<Scalars>());

        var block = Declaration(file, "scalarsSchema");
        block.Should().StartWith("export const scalarsSchema = z.object({\n");
        block.Should().NotContain(".strict(").And.NotContain(".passthrough(");
        MemberNames(block).Should().Equal("text", "flag", "id", "at", "day", "clock", "span", "int32", "int64", "int16", "octet",
            "real", "single", "money");
        file.Should().Contain("export type Scalars = z.infer<typeof scalarsSchema>\n");
    }

    [Fact]
    public void Scalars_map_to_their_zod_types()
    {
        var block = Declaration(Generate(a => a.Response<Scalars>()), "scalarsSchema");

        Member(block, "text").Should().Be("z.string()");
        Member(block, "flag").Should().Be("z.boolean()");
        Member(block, "at").Should().Be("z.iso.datetime({ offset: true })");
        Member(block, "day").Should().Be("z.iso.date()");
        Member(block, "clock").Should().Be("z.iso.time()");
        Member(block, "span").Should().Be("z.string()");
    }

    [Fact]
    public void A_guid_uses_the_one_shared_primitive()
    {
        var file = Generate(a => a.Response<Scalars>());

        Member(Declaration(file, "scalarsSchema"), "id").Should().Be("guidSchema");
        file.Should().Contain("import { guidSchema } from './primitives'\n");
    }

    [Theory]
    [InlineData("int32")]
    [InlineData("int64")]
    [InlineData("int16")]
    [InlineData("octet")]
    public void Integers_are_checked_as_integers(string member)
    {
        Member(Declaration(Generate(a => a.Response<Scalars>()), "scalarsSchema"), member).Should().Be("z.number().int()");
    }

    [Theory]
    [InlineData("real")]
    [InlineData("single")]
    [InlineData("money")]
    public void Fractional_numbers_are_plain_numbers(string member)
    {
        Member(Declaration(Generate(a => a.Response<Scalars>()), "scalarsSchema"), member).Should().Be("z.number()");
    }

    [Fact]
    public void A_notnull_generic_parameter_is_not_nullable_and_its_annotation_is()
    {
        var block = Declaration(Generate(a => a.Response<Page<Leaf>>().Rename<Page<Leaf>>("LeafPage")), "leafPageSchema");

        Member(block, "items").Should().Be("z.array(leafSchema)");
        Member(block, "single").Should().Be("leafSchema");
        Member(block, "picked").Should().Be("leafSchema.nullable()");
    }

    [Fact]
    public void Nullable_reference_and_value_types_are_nullable_but_present()
    {
        var block = Declaration(Generate(a => a.Response<Nullables>()), "nullablesSchema");

        Member(block, "text").Should().Be("z.string().nullable()");
        Member(block, "count").Should().Be("z.number().int().nullable()");
        Member(block, "id").Should().Be("guidSchema.nullable()");
        Member(block, "leaf").Should().Be("leafSchema.nullable()");
        Member(block, "at").Should().Be("z.iso.datetime({ offset: true }).nullable()");
    }

    [Fact]
    public void Json_names_come_from_the_host_serializer()
    {
        var block = Declaration(Generate(a => a.Response<Renamed>()), "renamedSchema");

        MemberNames(block).Should().Equal("custom_name", "pascalCase");
    }

    [Fact]
    public void Conditionally_ignored_members_are_optional_and_always_ignored_ones_are_left_out()
    {
        var block = Declaration(Generate(a => a.Response<Ignored>()), "ignoredSchema");

        MemberNames(block).Should().Equal("kept", "sometimes", "counted");
        Member(block, "sometimes").Should().Be("z.string().nullable().optional()");
        Member(block, "counted").Should().Be("z.number().int().optional()");
    }

    [Fact]
    public void Collections_and_arrays_become_arrays_with_their_element_nullability()
    {
        var block = Declaration(Generate(a => a.Response<Collections>()), "collectionsSchema");

        Member(block, "list").Should().Be("z.array(z.string())");
        Member(block, "array").Should().Be("z.array(z.string())");
        Member(block, "nullableItems").Should().Be("z.array(z.string().nullable())");
        Member(block, "nullableList").Should().Be("z.array(leafSchema).nullable()");
    }

    [Fact]
    public void String_keyed_dictionaries_become_records()
    {
        var block = Declaration(Generate(a => a.Response<Collections>()), "collectionsSchema");

        Member(block, "map").Should().Be("z.record(z.string(), z.number().int())");
        Member(block, "nullableValues").Should().Be("z.record(z.string(), z.string().nullable())");
    }

    [Fact]
    public void Json_elements_and_objects_are_unknown()
    {
        var block = Declaration(Generate(a => a.Response<Untyped>()), "untypedSchema");

        Member(block, "element").Should().Be("z.unknown()");
        Member(block, "anything").Should().Be("z.unknown()");
        Member(block, "maybeAnything").Should().Be("z.unknown()");
    }

    [Fact]
    public void A_string_enum_lists_its_wire_names()
    {
        var file = Generate(a => a.Response<Enums>());

        Declaration(file, "colourSchema").Should().Be("export const colourSchema = z.enum(['Red', 'deep-blue'])\n" +
            "export type Colour = z.infer<typeof colourSchema>\n");
        Declaration(file, "shadeSchema").Should().StartWith("export const shadeSchema = z.enum(['Light', 'Dark'])\n");
        Member(Declaration(file, "enumsSchema"), "maybeColour").Should().Be("colourSchema.nullable()");
    }

    [Fact]
    public void A_numeric_enum_is_a_union_of_literals_with_a_name_map()
    {
        var file = Generate(a => a.Response<Enums>());

        file.Should().Contain("export const Priority = { Low: 0, High: 5 } as const\n" +
            "export const prioritySchema = z.literal([0, 5])\n" +
            "export type Priority = z.infer<typeof prioritySchema>\n");
    }

    [Fact]
    public void An_unknown_tolerant_enum_accepts_any_string_typed_as_its_names()
    {
        var file = Generate(a => a.Response<Enums>());

        file.Should().Contain("export const phaseValues = ['Unknown', 'Running'] as const\n" +
            "export type Phase = (typeof phaseValues)[number]\n" +
            "export const phaseSchema = z.custom<Phase | (string & {})>((value) => typeof value === 'string')\n");
        Member(Declaration(file, "enumsSchema"), "phase").Should().Be("phaseSchema");
    }

    [Fact]
    public void A_flags_enum_fails()
    {
        Failure(a => a.Response<FlagsHolder>()).Should().Contain("Permissions").And.Contain("[Flags]");
    }

    [Fact]
    public void A_custom_converter_fails_until_a_hand_written_schema_is_registered()
    {
        Failure(a => a.Response<UsesWrapped>()).Should().Contain(nameof(Wrapped)).And.Contain(nameof(CustomConvertedJsonConverter));

        var file = Generate(a => a.Response<UsesWrapped>().HandWritten<Wrapped>("../wrapped", "wrappedSchema"));
        file.Should().Contain("import { wrappedSchema } from '../wrapped'\n");
        Member(Declaration(file, "usesWrappedSchema"), "wrapped").Should().Be("wrappedSchema");
        file.Should().NotContain("export const wrappedSchema");
    }

    [Fact]
    public void Polymorphism_fails()
    {
        Failure(a => a.Response<UsesShape>()).Should().Contain(nameof(Shape)).And.Contain("polymorphic");
    }

    [Fact]
    public void An_abstract_type_fails()
    {
        Failure(a => a.Response<UsesAbstract>()).Should().Contain(nameof(AbstractBase)).And.Contain("abstract");
    }

    [Fact]
    public void A_type_without_a_mapping_fails()
    {
        Failure(a => a.Response<UsesDateTime>()).Should().Contain("DateTime").And.Contain("UsesDateTime.At");
    }

    [Fact]
    public void A_dictionary_keyed_by_anything_but_string_fails()
    {
        Failure(a => a.Response<GuidKeyed>()).Should().Contain("GuidKeyed.Map").And.Contain("key");
    }

    [Fact]
    public void A_dictionary_keyed_by_a_hand_written_type_validates_its_keys_with_that_schema()
    {
        Failure(a => a.Response<WrappedKeyed>()).Should().Contain("WrappedKeyed.Map").And.Contain(nameof(Wrapped));

        var file = Generate(a => a.Response<WrappedKeyed>().HandWritten<Wrapped>("../wrapped", "wrappedSchema"));
        file.Should().Contain("import { wrappedSchema } from '../wrapped'\n");
        Member(Declaration(file, "wrappedKeyedSchema"), "map").Should().Be("z.record(wrappedSchema, z.number().int())");
    }

    [Fact]
    public void Extension_data_fails()
    {
        Failure(a => a.Response<WithExtensionData>()).Should().Contain("WithExtensionData.Extra");
    }

    [Fact]
    public void A_bound_string_member_is_an_enum_of_the_class_constants()
    {
        var file = Generate(a => a.Response<Lamp>()
            .Member<Lamp>(nameof(Lamp.State)).Constants(typeof(LampStates))
            .Member<Lamp>(nameof(Lamp.History)).Constants(typeof(LampStates))
            .Member<Lamp>(nameof(Lamp.Previous)).Constants(typeof(LampStates)));

        file.Should().Contain("export const lampStatesSchema = z.enum(['on', 'off'])\nexport type LampStates = z.infer<typeof lampStatesSchema>\n");
        var block = Declaration(file, "lampSchema");
        Member(block, "state").Should().Be("lampStatesSchema");
        Member(block, "history").Should().Be("z.array(lampStatesSchema)");
        Member(block, "previous").Should().Be("lampStatesSchema.nullable()");
    }

    [Fact]
    public void Binding_a_member_that_is_not_a_string_fails()
    {
        Failure(a => a.Response<Overridden>().Member<Overridden>(nameof(Overridden.Count)).Constants(typeof(LampStates)))
            .Should().Contain("Overridden.Count");
    }

    [Fact]
    public void A_dto_suffix_is_dropped_from_the_names()
    {
        var file = Generate(a => a.Response<LeafDto>());

        file.Should().Contain("export const leafSchema = z.object(").And.Contain("export type Leaf = z.infer<typeof leafSchema>");
    }

    [Fact]
    public void Two_types_with_one_name_fail_until_one_is_renamed()
    {
        Failure(a => a.Response<Fixtures.Clash.UsesBothLeaves>()).Should().Contain("Leaf").And.Contain("Rename");

        var file = Generate(a => a.Response<Fixtures.Clash.UsesBothLeaves>().Rename<Fixtures.Clash.Leaf>("OtherLeaf"));
        var block = Declaration(file, "usesBothLeavesSchema");
        Member(block, "first").Should().Be("leafSchema");
        Member(block, "second").Should().Be("otherLeafSchema");
    }

    [Fact]
    public void A_dependency_is_declared_before_the_type_that_uses_it()
    {
        var file = Generate(a => a.Response<Outer>());

        file.IndexOf("export const innerSchema", StringComparison.Ordinal).Should()
            .BeLessThan(file.IndexOf("export const middleSchema", StringComparison.Ordinal));
        file.IndexOf("export const middleSchema", StringComparison.Ordinal).Should()
            .BeLessThan(file.IndexOf("export const outerSchema", StringComparison.Ordinal));
    }

    [Fact]
    public void A_recursive_reference_is_deferred()
    {
        var block = Declaration(Generate(a => a.Response<TreeNode>()), "treeNodeSchema");

        block.Should().Contain("  get children() {\n    return z.array(treeNodeSchema)\n  },\n");
        block.Should().Contain("  get parent() {\n    return treeNodeSchema.nullable()\n  },\n");
        Member(block, "name").Should().Be("z.string()");
    }

    [Fact]
    public void Mutually_recursive_types_defer_the_back_reference()
    {
        var file = Generate(a => a.Response<CycleA>());

        file.Should().Contain("  get a() {\n    return cycleASchema.nullable()\n  },\n");
        Member(Declaration(file, "cycleASchema"), "b").Should().Be("cycleBSchema");
    }

    [Fact]
    public void An_empty_record_is_an_empty_object()
    {
        Declaration(Generate(a => a.Response<EmptyRecord>()), "emptyRecordSchema").Should()
            .StartWith("export const emptyRecordSchema = z.object({})\n");
    }

    [Fact]
    public void Output_is_deterministic()
    {
        Action<AreaBuilder> define = a => a.Response<Enums>().Response<Collections>().Response<TreeNode>().Response<Scalars>();

        Generate(define).Should().Be(Generate(define));
    }

    [Fact]
    public void A_type_reached_from_two_areas_is_emitted_in_the_first_by_name_and_imported_by_the_other()
    {
        var files = GenerateAll(
            new TestArea("beta", a => a.Response<UsesSharedB>()),
            new TestArea("alpha", a => a.Response<UsesSharedA>()));

        files["frontend/src/contracts/generated/alpha.ts"].Should().Contain("export const sharedSchema");
        files["frontend/src/contracts/generated/beta.ts"].Should().NotContain("export const sharedSchema")
            .And.Contain("import { sharedSchema } from './alpha'\n");
    }

    [Fact]
    public void A_type_is_emitted_in_the_area_that_registers_it_as_a_root()
    {
        var files = GenerateAll(
            new TestArea("beta", a => a.Response<UsesSharedB>().Response<Shared>()),
            new TestArea("alpha", a => a.Response<UsesSharedA>()));

        files["frontend/src/contracts/generated/beta.ts"].Should().Contain("export const sharedSchema");
        files["frontend/src/contracts/generated/alpha.ts"].Should().Contain("import { sharedSchema } from './beta'\n");
    }

    [Fact]
    public void A_root_registered_by_two_areas_fails()
    {
        FailureOf(
            new TestArea("alpha", a => a.Response<Shared>()),
            new TestArea("beta", a => a.Response<Shared>())).Should().Contain("Shared").And.Contain("alpha").And.Contain("beta");
    }

    [Fact]
    public void A_type_reached_through_another_areas_root_belongs_to_that_area()
    {
        var files = GenerateAll(
            new TestArea("beta", a => a.Response<OwnedRoot>().Response<UsesOwnedDetail>()),
            new TestArea("alpha", a => a.Response<UsesOwnedRoot>()));

        files["frontend/src/contracts/generated/beta.ts"].Should().Contain("export const ownedDetailSchema");
        files["frontend/src/contracts/generated/alpha.ts"].Should().NotContain("ownedDetailSchema")
            .And.Contain("import { ownedRootSchema } from './beta'\n");
    }

    [Fact]
    public void Areas_that_import_each_other_fail()
    {
        FailureOf(
            new TestArea("alpha", a => a.Response<CycleA>()),
            new TestArea("beta", a => a.Response<CycleB>())).Should().Contain("alpha").And.Contain("beta").And.Contain("cycle");
    }

    [Fact]
    public void A_hand_written_type_that_an_area_generates_fails()
    {
        FailureOf(
            new TestArea("alpha", a => a.Response<Shared>()),
            new TestArea("beta", a => a.Response<UsesSharedB>().HandWritten<Shared>("../shared", "sharedSchema")))
            .Should().Contain("Shared").And.Contain("hand-written");
    }

    [Fact]
    public void Request_bounds_are_emitted()
    {
        var file = Generate(a => a.Request<Bounded>());
        var block = Declaration(file, "boundedSchema");

        Member(block, "name").Should().Be("z.string().min(2).max(10)");
        Member(block, "code").Should().Be("z.string().refine(isNotBlank)");
        Member(block, "loose").Should().Be("z.string()");
        Member(block, "owner").Should().Be("guidSchema");
        Member(block, "plain").Should().Be("z.string().refine(hasNoControlCharacters)");
        Member(block, "multiline").Should().Be("z.string().refine(hasNoControlCharactersExceptLineBreaks)");
        Member(block, "count").Should().Be("z.number().int().min(1).max(10)");
        Member(block, "ratio").Should().Be("z.number().gt(0.5).lt(2.5)");
        Member(block, "slug").Should().Be("z.string().regex(/^(?:[a-z]+\\/x)?$/)");
        Member(block, "tags").Should().Be("z.array(z.string()).min(1).max(3)");
        Member(block, "ids").Should().Be("z.array(guidSchema).max(5)");
        Member(block, "short").Should().Be("z.string().max(4)");
        Member(block, "note").Should().Be("z.string().max(5).nullable().optional()");
        file.Should().Contain("import { guidSchema, hasNoControlCharacters, hasNoControlCharactersExceptLineBreaks, isNotBlank } from './primitives'\n");
    }

    [Fact]
    public void Bounds_reach_types_nested_in_a_request()
    {
        Member(Declaration(Generate(a => a.Request<BoundedOuter>()), "boundedInnerSchema"), "code").Should().Be("z.string().max(3)");
    }

    [Fact]
    public void Response_types_carry_no_bounds()
    {
        Member(Declaration(Generate(a => a.Response<BoundedOuter>()), "boundedInnerSchema"), "code").Should().Be("z.string()");
    }

    [Fact]
    public void A_type_reached_from_a_request_and_a_response_carries_no_bounds()
    {
        var file = Generate(a => a.Request<BothWaysRequest>().Response<BothWaysResponse>());

        Member(Declaration(file, "bothWaysSchema"), "code").Should().Be("z.string()");
    }

    [Fact]
    public void An_unmapped_validation_attribute_fails_until_it_is_ignored_with_a_reason()
    {
        Failure(a => a.Request<EmailRequest>()).Should().Contain("EmailAddress").And.Contain("EmailRequest.Email");

        var file = Generate(a => a.Request<EmailRequest>().IgnoreValidation<EmailAddressAttribute>("the server's check is the authority"));
        Member(Declaration(file, "emailRequestSchema"), "email").Should().Be("z.string()");
    }

    [Fact]
    public void A_bound_on_a_member_of_the_wrong_type_fails()
    {
        Failure(a => a.Request<MisplacedBound>()).Should().Contain("MisplacedBound.Number");
    }

    [Fact]
    public void A_request_member_the_server_can_do_without_is_optional()
    {
        var defaulted = Declaration(Generate(a => a.Request<DefaultedRequest>()), "defaultedRequestSchema");
        Member(defaulted, "name").Should().Be("z.string()");
        Member(defaulted, "nickname").Should().Be("z.string().nullable().optional()");
        Member(defaulted, "flag").Should().Be("z.boolean()");
        Member(defaulted, "comment").Should().Be("z.string().nullable().optional()");
        Member(defaulted, "count").Should().Be("z.number().int().optional()");

        var properties = Declaration(Generate(a => a.Request<OptionalRequest>()), "optionalRequestSchema");
        Member(properties, "name").Should().Be("z.string()");
        Member(properties, "comment").Should().Be("z.string().nullable().optional()");
        Member(properties, "version").Should().Be("z.number().int()");
    }

    [Fact]
    public void A_response_member_with_a_default_is_still_present()
    {
        Member(Declaration(Generate(a => a.Response<DefaultedResponse>()), "defaultedResponseSchema"), "comment")
            .Should().Be("z.string().nullable()");
    }

    [Fact]
    public void An_optional_override_makes_a_member_optional()
    {
        var block = Declaration(Generate(a => a.Response<Overridden>()
            .Member<Overridden>(nameof(Overridden.Label)).Optional("an older backend does not write it")), "overriddenSchema");

        Member(block, "label").Should().Be("z.string().nullable().optional()");
    }

    [Fact]
    public void A_loose_enum_override_accepts_any_string()
    {
        var block = Declaration(Generate(a => a.Response<Overridden>()
            .Member<Overridden>(nameof(Overridden.Colour)).LooseEnum("a newer backend may add colours")), "overriddenSchema");

        Member(block, "colour").Should().Be("z.custom<Colour | (string & {})>((value) => typeof value === 'string')");
    }

    [Fact]
    public void A_default_override_fills_an_absent_member()
    {
        var block = Declaration(Generate(a => a.Response<Overridden>()
            .Member<Overridden>(nameof(Overridden.Count)).Default(0, "an older backend does not write it")
            .Member<Overridden>(nameof(Overridden.Enabled)).Default(false, "an older backend does not write it")
            .Member<Overridden>(nameof(Overridden.Label)).Default(null, "an older backend does not write it")), "overriddenSchema");

        Member(block, "count").Should().Be("z.number().int().default(0)");
        Member(block, "enabled").Should().Be("z.boolean().default(false)");
        Member(block, "label").Should().Be("z.string().nullable().default(null)");
    }

    [Fact]
    public void An_empty_default_override_fills_an_absent_collection()
    {
        var block = Declaration(Generate(a => a.Response<OverriddenCollections>()
            .Member<OverriddenCollections>(nameof(OverriddenCollections.Tags)).DefaultEmpty("an older backend does not write it")
            .Member<OverriddenCollections>(nameof(OverriddenCollections.Counts)).DefaultEmpty("an older backend does not write it")
            .Member<OverriddenCollections>(nameof(OverriddenCollections.Aliases)).DefaultEmpty("an older backend does not write it")),
            "overriddenCollectionsSchema");

        Member(block, "tags").Should().Be("z.array(z.string()).default([])");
        Member(block, "counts").Should().Be("z.record(z.string(), z.number().int()).default({})");
        Member(block, "aliases").Should().Be("z.array(z.string()).nullable().default([])");
    }

    [Fact]
    public void An_empty_default_on_a_scalar_fails()
    {
        Failure(a => a.Response<OverriddenCollections>()
            .Member<OverriddenCollections>(nameof(OverriddenCollections.Name)).DefaultEmpty("an older backend does not write it"))
            .Should().Contain("OverriddenCollections.Name").And.Contain("empty default");
    }

    [Fact]
    public void An_override_needs_a_reason()
    {
        Failure(a => a.Response<Overridden>().Member<Overridden>(nameof(Overridden.Label)).Optional(" ")).Should().Contain("reason");
    }

    [Fact]
    public void An_override_on_a_member_that_does_not_exist_fails()
    {
        Failure(a => a.Response<Overridden>().Member<Overridden>("Missing").Optional("stale")).Should().Contain("Overridden.Missing");
    }

    [Fact]
    public void A_registration_the_run_never_uses_fails()
    {
        Failure(a => a.Response<Leaf>().Member<Overridden>(nameof(Overridden.Label)).Optional("stale")).Should().Contain("Overridden");
        Failure(a => a.Response<Leaf>().HandWritten<Wrapped>("../wrapped", "wrappedSchema")).Should().Contain("Wrapped");
        Failure(a => a.Response<Leaf>().Rename<Shared>("Other")).Should().Contain("Shared");
    }

    [Fact]
    public void Primitives_are_generated_once()
    {
        var files = GenerateAll(new TestArea(Area, a => a.Response<Leaf>()));

        files.Should().ContainKey("frontend/src/contracts/generated/primitives.ts");
        files["frontend/src/contracts/generated/primitives.ts"].Should().Contain("export const guidSchema = ")
            .And.Contain("export function hasNoControlCharacters(");
    }

    [Fact]
    public void Generated_files_carry_the_banner_and_no_semicolons()
    {
        var file = Generate(a => a.Request<Bounded>().Response<Enums>());

        file.Should().StartWith("// AUTO-GENERATED by backend/contracts-codegen from the C# contracts. DO NOT EDIT.\n");
        file.Split('\n').Where(line => !line.StartsWith("//", StringComparison.Ordinal)).Should().NotContain(line => line.EndsWith(';'));
    }

    private static string Generate(Action<AreaBuilder> define) => GenerateAll(new TestArea(Area, define))[AreaPath];

    private static Dictionary<string, string> GenerateAll(params ContractArea[] areas) =>
        ZodGenerator.Generate(areas).ToDictionary(file => file.RelativePath, file => file.Content);

    private static string Failure(Action<AreaBuilder> define) => FailureOf(new TestArea(Area, define));

    private static string FailureOf(params ContractArea[] areas)
    {
        var act = () => ZodGenerator.Generate(areas);
        return act.Should().Throw<ContractsCodegenException>().Which.Message;
    }

    private static string Declaration(string file, string schema)
    {
        var start = file.IndexOf($"export const {schema} = ", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"{schema} is declared in:\n{file}");
        var end = file.IndexOf("\n\n", start, StringComparison.Ordinal);
        return end < 0 ? file[start..] : file[start..(end + 1)];
    }

    private static IEnumerable<string> MemberNames(string block) =>
        MemberNames().Matches(block).Select(match => match.Groups[1].Value);

    private static string Member(string block, string name)
    {
        var match = Regex.Match(block, $@"^  {Regex.Escape(name)}: (.*),$", RegexOptions.Multiline);
        match.Success.Should().BeTrue($"member {name} is a plain member of:\n{block}");
        return match.Groups[1].Value;
    }

    [GeneratedRegex(@"^  (?:get )?([A-Za-z_][A-Za-z0-9_]*)(?:\(\) \{|:)", RegexOptions.Multiline)]
    private static partial Regex MemberNames();
}
