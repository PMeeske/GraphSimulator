// A compiled DSL program or step: an async Kleisli arrow StepContext → ValueTask<Result<StepContext>>.
global using StepArrow = System.Func<GraphSimulator.Core.StepContext, System.Threading.Tasks.ValueTask<GraphSimulator.Core.Functional.Result<GraphSimulator.Core.StepContext>>>;
