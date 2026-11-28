namespace Nas.Web;

/// <summary>
/// Navigation inside the "LXC containers" window: the list, the page of a container and its terminal. The pages receive it as a
/// cascading value; without it (a page opened on its own by its address) they keep their usual links.
/// </summary>
public sealed class LxcNav(Action<string?, bool> go)
{
    public void ShowList() => go(null, false);
    public void ShowDetail(string name) => go(name, false);
    public void ShowTerminal(string name) => go(name, true);
}
