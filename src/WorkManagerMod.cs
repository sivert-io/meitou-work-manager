using Meitou.Game.Host.Input;
using Meitou.Modding;
using Meitou.Simulation.Population;
using Meitou.Simulation;

namespace WorkManager;

// Work manager: rank your stations in one window, pick who each one takes, and everyone goes where their skills fit best. People with nothing
// to do train on your dummies until they hit the dummy's cap. Open it from the Work manager button under a character's stats, or with U
public sealed class WorkManagerMod : IMod
{
    public void Initialize(ModContext context)
    {
        Look.Warm();
        context.RegisterCommand("workmanager.edit", new WorkEditCodec());
        context.RegisterSnapshotExtra("workmanager.view", new SharedCodec<WorkView>());
        context.AddSystem("workmanager", build =>
        {
            var population = build.Find<PopulationSystem>();
            return new WorkClans(() => new WorkSystem(population, Path.Combine(context.Folder, "debug.txt")));
        }, SystemAnchor.End);
        context.AddFrame(frame => WorkSystem.Receive(frame.Snapshot));
        var ui = new WorkUi(context);
        context.AddUi(ui);
        MeitouWindow.Register(context, ui);
        // U is free in the game's own controls. The game leaves a default out when something else already has the key
        context.AddKeyAction("open", "Open the work manager", _ => ui.Toggle(), Binding.Of(Key.U));
    }
}
