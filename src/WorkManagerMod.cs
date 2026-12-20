using Meitou.Game.Host.Input;
using Meitou.Modding;
using Meitou.Simulation;

namespace WorkManager;

// Work manager: rank your stations in one window, pick who each one takes, and everyone goes where their skills fit best. People with nothing
// to do train on your dummies until they hit the dummy's cap. Open it from the Work manager button under a character's stats, or a key you bind in the controls
public sealed class WorkManagerMod : IMod
{
    public void Initialize(ModContext context)
    {
        context.RegisterCommand("workmanager.edit", new WorkEditCodec());
        context.AddSystem("workmanager", build => new WorkSystem(Path.Combine(context.Folder, "debug.txt")), SystemAnchor.End);
        var ui = new WorkUi(context);
        context.AddUi(ui);
        MeitouWindow.Register(context, ui);
        // J is the game's Rescue key, so the game leaves this default out; bind your own key in the controls
        context.AddKeyAction("open", "Open the work manager", _ => ui.Toggle(), Binding.Of(Key.J));
    }
}
