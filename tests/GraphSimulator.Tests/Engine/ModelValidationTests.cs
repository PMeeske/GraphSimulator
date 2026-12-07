using GraphSimulator.Core.Functional;

namespace GraphSimulator.Tests.Engine;

/// <summary>The whole model is validated at load time and every error is reported at once, with its model path.</summary>
public sealed class ModelValidationTests
{
    private const string Broken = """
        permissions:
          mail:
            read: { self: [Mail.Read] }
            denyCode: ErrorAccessDenied
        types:
          message:
            properties: { id: string readOnly, subject: string }
            defaults:
              createdDateTime: ${nowz()}
              lambdaSyntax: "${filter(input.tags, 'x eq )')}"
              lambdaFunction: "${mapitems(input.tags, 'nope(x)')}"
            hooks:
              beforeCreate: "validat(input.subject ne null)"
              beforeCreat: []
        services:
          graph:
            hosts: [graph.microsoft.com]
            namespaces: [microsoft.graph]
            resources:
              microsoft.graph.getByIds:
                action: { steps: [] }
              users:
                collection: person
                permissions: mial
                children:
                  folders:
                    view: { source: ../x, where: "item.a eq )" }
                  act:
                    action:
                      steps:
                        - let: { a: 1 }
                          set: { b: 2 }
                        - "log('unterminated"
          arm:
            hosts: [management.azure.com]
            protocol: arm
        seed:
          - create: { value: {} }
        """;

    [Fact]
    public async Task BrokenModel_ReportsEveryErrorWithItsPath()
    {
        var ex = await Assert.ThrowsAsync<DslValidationException>(async () => await TestHost.EngineAsync(Broken));
        var errors = ex.Errors.Select(e => e.ToString()).ToList();

        string[][] expected =
        [
            ["permissions.mail.denyCode", "Unknown permission-set key 'denyCode'"],
            ["types.message.defaults.createdDateTime", "Unknown function(s) 'nowz'"],
            ["types.message.defaults.lambdaSyntax (in filter/mapitems)", "Invalid expression 'x eq )'"],
            ["types.message.defaults.lambdaFunction (in filter/mapitems)", "Unknown function(s) 'nope'"],
            ["types.message.hooks.beforeCreate|0.validat", "Unknown step 'validat'"],
            ["types.message.hooks.beforeCreat", "Unknown hook"],
            ["services.graph.resources.users", "Unknown type 'person'"],
            ["services.graph.resources.microsoft.graph.getByIds", "Unreachable: 'microsoft.graph.getByIds'"],
            ["services.graph.resources.users.permissions", "Unknown permission set 'mial'"],
            ["services.graph.resources.users.children.folders.view.where", "Invalid expression"],
            ["services.graph.resources.users.children.act.action.steps[0]", "several actions"],
            ["services.graph.resources.users.children.act.action.steps[1]", "Unterminated quote"],
            ["services.arm.protocol", "No handler serves protocol 'arm'"],
            ["seed[0].create.in", "'in' (target collection path) is required"],
        ];

        foreach (var (path, message) in expected.Select(e => (e[0], e[1])))
        {
            Assert.Contains(errors, e => e.StartsWith(path + ":", StringComparison.Ordinal) && e.Contains(message, StringComparison.Ordinal));
        }

        Assert.Equal(expected.Length, errors.Count);
    }

    [Fact]
    public async Task ValidModel_Loads()
    {
        var engine = await TestHost.EngineAsync(MailModel.Yaml(MailModel.SendMailAsPipe));
        Assert.True(engine.Store.EntityCount > 0);
    }

    [Fact]
    public void A_manifest_overrides_settings_of_the_packs_it_includes()
    {
        // A file's own content merges before its includes (an included pack replaces its scalars); `overrides` merges after.
        var directory = Directory.CreateTempSubdirectory("graphsim-overrides-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(directory, "pack.yaml"), "settings:\n  clock:\n    scale: 1\n    name: pack\n  list: [a]\n");
            File.WriteAllText(
                Path.Combine(directory, "run.yaml"),
                "include:\n  - pack.yaml\nsettings:\n  clock:\n    scale: 5\n    own: kept\noverrides:\n  settings:\n    clock:\n      scale: 0.25\n    list: [b]\n");

            var model = GraphSimulator.Core.Model.SimulationModel.Load(Path.Combine(directory, "run.yaml"));
            var settings = model.Section("settings")!;

            Assert.Equal(0.25, settings["clock"]!["scale"]!.GetValue<double>());
            Assert.Equal("pack", settings["clock"]!["name"]!.GetValue<string>());
            Assert.Equal("kept", settings["clock"]!["own"]!.GetValue<string>());
            Assert.Equal(["a", "b"], settings["list"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray());
            Assert.Null(model.Section("overrides"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
