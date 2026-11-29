namespace Nas.Web;

/// <summary>
/// Navigation interne de la fenêtre Docker : les pages demandent une section (« containers », « images », « stacks »,
/// « volumes », « status ») au lieu de quitter la fenêtre. Absente quand la page est ouverte seule par son adresse.
/// </summary>
public sealed class DockerNav(Action<string> go, Action<string> terminal)
{
    public void Go(string section) => go(section);

    /// <summary>The terminal of a container, in place of the list.</summary>
    public void ShowTerminal(string container) => terminal(container);
}
