namespace Recubin;

// The Instance that inherited from Service class is non removable by game.
internal class Service : Instance {
    public sealed override void Destroy() {
        Console.Error.WriteLine("Warning: Services cannot be destroyed through Destroy().");
    }
}
