namespace Nas.Web;

/// <summary>
/// Navigation inside the "LXC containers" window: the list and the terminal of a container. The pages receive it as a cascading
/// value; without it (a page opened on its own by its address) they keep their usual links.
/// </summary>
public sealed class LxcNav(Action<string?> go)
{
    public void ShowList() => go(null);
    public void ShowTerminal(string name) => go(name);
}
