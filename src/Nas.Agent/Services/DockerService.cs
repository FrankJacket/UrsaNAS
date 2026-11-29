using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using Nas.Contracts;

namespace Nas.Agent.Services;

/// <summary>Une image présente sur le NAS ; <c>RepoDigests</c> est vide si elle y a été construite ou chargée.</summary>
public sealed record LocalImage(string Id, IReadOnlyList<string> RepoDigests);

public sealed record ContainerImage(string Id, string Name, string Image, string ImageId, string? Project, LocalImage? Local);

/// <summary>Lecture de la sortie de la commande docker (formats « {{json .}} » : une ligne JSON par objet).</summary>
public static class DockerParser
{
    static IEnumerable<JsonElement> Lines(string text)
    {
        foreach (var line in text.Replace("\r\n", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            JsonDocument? doc = null;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException) { }
            if (doc is not null) yield return doc.RootElement.Clone();
        }
    }

    static string S(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    /// <summary>« 10.5MiB », « 1.2GB », « 512kB » → octets (Docker mélange les unités décimales et binaires).</summary>
    public static long ParseSize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        var t = text.Trim();
        var i = 0;
        while (i < t.Length && (char.IsDigit(t[i]) || t[i] == '.')) i++;
        if (i == 0 || !double.TryParse(t[..i], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return 0;
        double mult = t[i..].Trim().ToLowerInvariant() switch
        {
            "b" or "" => 1,
            "kb" => 1e3, "mb" => 1e6, "gb" => 1e9, "tb" => 1e12,
            "kib" => 1024, "mib" => 1024.0 * 1024, "gib" => 1024.0 * 1024 * 1024, "tib" => 1024.0 * 1024 * 1024 * 1024,
            _ => 1,
        };
        return (long)(n * mult);
    }

    public static IReadOnlyList<ContainerInfo> ParseContainers(string text) =>
        Lines(text).Select(e => new ContainerInfo(S(e, "ID"), S(e, "Names").Split(',')[0], S(e, "Image"), S(e, "State"), S(e, "Status"),
            S(e, "Ports"), ProjectOf(S(e, "Labels")))).ToList();

    static string? ProjectOf(string labels)
    {
        const string key = "com.docker.compose.project=";
        foreach (var l in labels.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (l.StartsWith(key, StringComparison.Ordinal)) return l[key.Length..];
        return null;
    }

    public static IReadOnlyList<ContainerStats> ParseStats(string text) =>
        Lines(text).Select(e =>
        {
            var cpu = S(e, "CPUPerc").TrimEnd('%');
            var mem = S(e, "MemUsage").Split('/');
            return new ContainerStats(S(e, "ID"),
                double.TryParse(cpu, NumberStyles.Float, CultureInfo.InvariantCulture, out var c) ? c : 0,
                ParseSize(mem[0]), mem.Length > 1 ? ParseSize(mem[1]) : 0);
        }).ToList();

    public static IReadOnlyList<ImageInfo> ParseImages(string text) =>
        Lines(text).Select(e => new ImageInfo(S(e, "ID"), S(e, "Repository"), S(e, "Tag"), ParseSize(S(e, "Size")), S(e, "CreatedSince"))).ToList();

    /// <summary>« docker inspect » de conteneurs (un tableau JSON) : l'image demandée et celle réellement utilisée.</summary>
    public static IReadOnlyList<(string ContainerId, string Image, string ImageId)> ParseContainerImages(string inspectJson)
    {
        using var doc = JsonDocument.Parse(inspectJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        return doc.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            .Select(e => (ContainerId: Str(e, "Id"), Image: e.TryGetProperty("Config", out var c) ? Str(c, "Image") : "", ImageId: Str(e, "Image")))
            .Where(x => x.ContainerId.Length > 0 && x.Image.Length > 0).ToList();
    }

    /// <summary>« docker image inspect » (un objet JSON) : identifiant et empreintes de registre de l'image.</summary>
    public static LocalImage? ParseLocalImage(string text)
    {
        var e = Lines(text).FirstOrDefault();
        if (e.ValueKind != JsonValueKind.Object || Str(e, "Id") is not { Length: > 0 } id) return null;
        var digests = e.TryGetProperty("RepoDigests", out var d) && d.ValueKind == JsonValueKind.Array
            ? d.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : [];
        return new(id, digests);
    }

    public static IReadOnlyList<DockerVolume> ParseVolumes(string text) =>
        Lines(text).Select(e => new DockerVolume(S(e, "Name"), S(e, "Driver"), S(e, "Mountpoint"))).ToList();

    public static IReadOnlyList<DockerNetwork> ParseNetworks(string text) =>
        Lines(text).Select(e => new DockerNetwork(S(e, "ID"), S(e, "Name"), S(e, "Driver"), S(e, "Scope"))).ToList();

    /// <summary>Ajoute à chaque réseau les détails de « docker network inspect » (un tableau JSON) ; un réseau absent de la réponse reste tel quel.</summary>
    public static IReadOnlyList<DockerNetwork> MergeNetworkDetails(IReadOnlyList<DockerNetwork> list, string inspectJson)
    {
        using var doc = JsonDocument.Parse(inspectJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        var byId = doc.RootElement.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object)
            .Select(e => (Id: e.TryGetProperty("Id", out var i) ? i.GetString() ?? "" : "", Element: e)).Where(x => x.Id.Length > 0).ToList();
        return list.Select(n =>
        {
            var found = byId.Where(x => x.Id.StartsWith(n.Id, StringComparison.Ordinal)).Select(x => x.Element).FirstOrDefault();
            if (found.ValueKind != JsonValueKind.Object) return n;
            var configs = found.TryGetProperty("IPAM", out var ipam) && ipam.ValueKind == JsonValueKind.Object
                && ipam.TryGetProperty("Config", out var cfg) && cfg.ValueKind == JsonValueKind.Array ? cfg.EnumerateArray().ToList() : [];
            string? Join(string key) => NullIfEmpty(string.Join(", ", configs.Select(c => Str(c, key)).Where(s => s.Length > 0)));
            var options = found.TryGetProperty("Options", out var o) && o.ValueKind == JsonValueKind.Object ? o : default;
            string Opt(string key) => options.ValueKind == JsonValueKind.Object ? Str(options, key) : "";
            var containers = found.TryGetProperty("Containers", out var cs) && cs.ValueKind == JsonValueKind.Object
                ? cs.EnumerateObject().Select(p => Str(p.Value, "Name")).Where(s => s.Length > 0).Order(StringComparer.OrdinalIgnoreCase).ToList() : [];
            var mode = Opt("macvlan_mode") is { Length: > 0 } m ? m : Opt("ipvlan_mode");
            var ipv6 = found.TryGetProperty("EnableIPv6", out var v6) && v6.ValueKind == JsonValueKind.True
                || found.TryGetProperty("EnableIPv6", out var v6b) && v6b.ValueKind == JsonValueKind.String && v6b.GetString() == "true";
            return n with
            {
                Subnet = Join("Subnet"), Gateway = Join("Gateway"), IpRange = Join("IPRange"), Ipv6 = ipv6,
                Containers = containers, Parent = NullIfEmpty(Opt("parent")), Mode = NullIfEmpty(mode),
            };
        }).ToList();
    }

    /// <summary>Ajoute à chaque conteneur ses réseaux et adresses, lus dans « docker inspect » (un tableau JSON) ; un conteneur absent de la réponse reste tel quel.</summary>
    public static IReadOnlyList<ContainerInfo> MergeContainerNetworks(IReadOnlyList<ContainerInfo> list, string inspectJson)
    {
        using var doc = JsonDocument.Parse(inspectJson);
        var items = doc.RootElement.ValueKind switch
        {
            JsonValueKind.Array => doc.RootElement.EnumerateArray().ToList(),
            JsonValueKind.Object => [doc.RootElement],
            _ => [],
        };
        var byId = items.Where(e => e.ValueKind == JsonValueKind.Object)
            .Select(e => (Id: Str(e, "Id"), Element: e)).Where(x => x.Id.Length > 0).ToList();
        return list.Select(c =>
        {
            var found = byId.Where(x => x.Id.StartsWith(c.Id, StringComparison.Ordinal)).Select(x => x.Element).FirstOrDefault();
            if (found.ValueKind != JsonValueKind.Object) return c;
            var nets = found.TryGetProperty("NetworkSettings", out var ns) && ns.ValueKind == JsonValueKind.Object
                && ns.TryGetProperty("Networks", out var n) && n.ValueKind == JsonValueKind.Object
                ? n.EnumerateObject().Select(p => new ContainerNet(p.Name, NullIfEmpty(Str(p.Value, "IPAddress")), NullIfEmpty(Str(p.Value, "GlobalIPv6Address")),
                    NullIfEmpty(Str(p.Value, "Gateway")), NullIfEmpty(Str(p.Value, "MacAddress")))).OrderBy(x => x.Network, StringComparer.OrdinalIgnoreCase).ToList()
                : [];
            return c with { Networks = nets };
        }).ToList();
    }

    static string Str(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    static string? NullIfEmpty(string s) => s.Length == 0 ? null : s;
}

/// <summary>
/// Gestion de Docker par la commande <c>docker</c> (sans shell). Les stacks Compose vivent dans <c>Docker:StacksDir/&lt;nom&gt;/compose.yml</c>.
/// Aucune option fournie par l'utilisateur n'atteint la commande : noms, images, ports, variables et volumes sont validés par
/// <see cref="Rules"/>, et aucun ne peut commencer par « - ».
/// </summary>
public sealed class DockerService(ICommandRunner run, IConfiguration cfg)
{
    // Une opération qui modifie Docker à la fois ; les lectures n'attendent pas (un téléchargement peut durer des minutes).
    readonly SemaphoreSlim _gate = new(1, 1);

    string Bin => cfg["Docker:Binary"] ?? "docker";
    string StacksDir => (cfg["Docker:StacksDir"] ?? "/var/lib/ursanas/stacks").TrimEnd('/', '\\');
    string StackFile(string name) => Path.Combine(StacksDir, name, "compose.yml");
    /// <summary>Le « .env » d'une stack : dans le dossier du compose.yml, où Compose le lit tout seul pour les variables du fichier.</summary>
    string EnvFile(string name) => Path.Combine(StacksDir, name, ".env");

    // ---- État

    public async Task<DockerStatus> StatusAsync(CancellationToken ct = default)
    {
        CommandResult v;
        try { v = await run.RunAsync(Bin, ["version", "--format", "{{.Server.Version}}"], ct: ct); }
        catch (Win32Exception) { return new(DockerState.NotInstalled, null, null); }
        if (v.ExitCode != 0) return new(DockerState.Stopped, null, null);
        string? compose = null;
        try
        {
            var c = await run.RunAsync(Bin, ["compose", "version", "--short"], ct: ct);
            if (c.ExitCode == 0) compose = c.StdOut.Trim();
        }
        catch (Win32Exception) { }
        return new(DockerState.Ready, v.StdOut.Trim(), compose);
    }

    async Task<string> Ok(IReadOnlyList<string> args, string what, CancellationToken ct)
    {
        CommandResult r;
        try { r = await run.RunAsync(Bin, args, ct: ct); }
        catch (Win32Exception) { throw new OperationException(Msg.F("Docker is not installed.")); }
        if (r.ExitCode == 0) return r.StdOut;
        var msg = (string.IsNullOrWhiteSpace(r.StdErr) ? r.StdOut : r.StdErr).Trim();
        throw new OperationException(Msg.F("{0} failed: {1}", what, msg));
    }

    async Task Mutate(Func<Task> action)
    {
        await _gate.WaitAsync();
        try { await action(); }
        finally { _gate.Release(); }
    }

    // ---- Conteneurs

    public async Task<IReadOnlyList<ContainerInfo>> ContainersAsync(CancellationToken ct = default) =>
        DockerParser.ParseContainers(await Ok(["ps", "-a", "--format", "{{json .}}"], "Listing containers", ct));

    /// <summary>Les conteneurs avec leurs réseaux et adresses IP ; si « inspect » échoue, la liste simple suffit.</summary>
    public async Task<IReadOnlyList<ContainerInfo>> ContainersDetailedAsync(CancellationToken ct = default)
    {
        var list = await ContainersAsync(ct);
        if (list.Count == 0) return list;
        try { return DockerParser.MergeContainerNetworks(list, await Ok(["inspect", .. list.Select(c => c.Id)], "Inspecting containers", ct)); }
        catch (OperationException) { return list; }
    }

    public async Task<IReadOnlyList<ContainerStats>> StatsAsync(CancellationToken ct = default) =>
        DockerParser.ParseStats(await Ok(["stats", "--no-stream", "--format", "{{json .}}"], "Reading the statistics", ct));

    public async Task<string> LogsAsync(string id, int tail, CancellationToken ct = default)
    {
        if (Rules.ValidateDockerName(id) is { } e) throw new OperationException(e);
        tail = Math.Clamp(tail, 1, 2000);
        CommandResult r;
        try { r = await run.RunAsync(Bin, ["logs", "--tail", tail.ToString(CultureInfo.InvariantCulture), "--timestamps", id], ct: ct); }
        catch (Win32Exception) { throw new OperationException(Msg.F("Docker is not installed.")); }
        if (r.ExitCode != 0) throw new OperationException(Msg.F("{0} failed: {1}", "Reading the logs", r.StdErr.Trim()));
        var text = r.StdOut + r.StdErr; // docker écrit les deux flux du conteneur séparément
        return text.Length > 200_000 ? text[^200_000..] : text;
    }

    public Task ContainerActionAsync(string id, string action, CancellationToken ct = default)
    {
        if (Rules.ValidateDockerName(id) is { } e) throw new OperationException(e);
        var (verb, what) = action switch
        {
            "start" => ("start", "Starting the container"),
            "stop" => ("stop", "Stopping the container"),
            "restart" => ("restart", "Restarting the container"),
            "remove" => ("rm", "Deleting the container"), // sans -f : un conteneur en marche doit d'abord être arrêté
            _ => throw new OperationException(Msg.F("Unknown action.")),
        };
        return Mutate(async () => await Ok([verb, id], what, ct));
    }

    /// <summary>« docker run -d » (ou « docker create » pour un conteneur qui doit rester arrêté) ; l'image est toujours le dernier argument.</summary>
    static List<string> RunArgs(RunContainerRequest r, string name, bool start)
    {
        var args = start ? new List<string> { "run", "-d" } : ["create"];
        args.AddRange(["--restart", r.Restart]);
        if (!string.IsNullOrEmpty(name)) { args.Add("--name"); args.Add(name); }
        if (!string.IsNullOrEmpty(r.Network)) { args.Add("--network"); args.Add(r.Network); }
        foreach (var p in r.Ports ?? []) { args.Add("-p"); args.Add(p); }
        foreach (var x in r.Env ?? []) { args.Add("-e"); args.Add(x); }
        foreach (var v in r.Volumes ?? []) { args.Add("-v"); args.Add(v); }
        if (r.Privileged) args.Add("--privileged");
        foreach (var cap in (r.CapAdd ?? []).Distinct()) args.Add("--cap-add=" + cap);
        foreach (var cap in (r.CapDrop ?? []).Distinct()) args.Add("--cap-drop=" + cap);
        args.Add(r.Image);
        return args;
    }

    // Un réseau qui n'existe pas encore est créé (les réseaux prédéfinis bridge, host et none existent toujours).
    async Task EnsureNetworkAsync(string? network, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(network)) return;
        var known = DockerParser.ParseNetworks(await Ok(["network", "ls", "--format", "{{json .}}"], "Listing networks", ct));
        if (!known.Any(n => n.Name == network)) await Ok(["network", "create", network], "Creating the network", ct);
    }

    public Task RunContainerAsync(RunContainerRequest r, CancellationToken ct = default)
    {
        if (Rules.ValidateRunContainer(r) is { } e) throw new OperationException(e);
        // Without one, Docker makes up a name that means nothing to the user.
        if (string.IsNullOrEmpty(r.Name)) throw new OperationException(Msg.F("Give the container a name."));
        return Mutate(async () =>
        {
            await EnsureNetworkAsync(r.Network, ct);
            await Ok(RunArgs(r, r.Name, start: true), "Starting the container", ct);
        });
    }

    // ---- Modification d'un conteneur

    async Task<(JsonElement Container, JsonElement Image)> InspectAsync(string id, CancellationToken ct)
    {
        var c = JsonDocument.Parse(await Ok(["inspect", "--type", "container", "--format", "{{json .}}", id], "Reading the container", ct)).RootElement.Clone();
        var imageId = c.TryGetProperty("Image", out var i) ? i.GetString() ?? "" : "";
        var image = JsonDocument.Parse(await Ok(["image", "inspect", "--format", "{{json .}}", imageId], "Reading the image", ct)).RootElement.Clone();
        return (c, image);
    }

    public async Task<ContainerSettings> SettingsAsync(string id, CancellationToken ct = default)
    {
        if (Rules.ValidateDockerName(id) is { } e) throw new OperationException(e);
        var (c, image) = await InspectAsync(id, ct);
        return new ContainerSettings(DockerInspect.Settings(c, image), DockerInspect.Running(c), DockerInspect.Stack(c), DockerInspect.Unsupported(c, image));
    }

    static bool SameList(IReadOnlyList<string>? a, IReadOnlyList<string>? b) =>
        (a ?? []).Order(StringComparer.Ordinal).SequenceEqual((b ?? []).Order(StringComparer.Ordinal));

    /// <summary>
    /// Applique de nouveaux réglages. Seule la politique de redémarrage change : « docker update », à chaud. Tout autre changement
    /// recrée le conteneur : l'ancien est arrêté et renommé, le nouveau est créé ; s'il échoue, l'ancien est remis en place tel quel.
    /// Les données des volumes et des dossiers du NAS restent ; ce qui était écrit dans le conteneur lui-même est perdu.
    /// </summary>
    public Task UpdateContainerAsync(string id, RunContainerRequest r, CancellationToken ct = default)
    {
        if (Rules.ValidateDockerName(id) is { } e0) throw new OperationException(e0);
        if (Rules.ValidateRunContainer(r) is { } e1) throw new OperationException(e1);
        return Mutate(async () =>
        {
            var (c, image) = await InspectAsync(id, ct);
            var current = DockerInspect.Settings(c, image);
            var name = string.IsNullOrEmpty(r.Name) ? current.Name! : r.Name;
            var sameExceptRestart = r.Image == current.Image && name == current.Name && (r.Network ?? "") == (current.Network ?? "")
                && SameList(r.Ports, current.Ports) && SameList(r.Env, current.Env) && SameList(r.Volumes, current.Volumes)
                && r.Privileged == current.Privileged
                && Rules.EffectiveCapabilities(r.Privileged, r.CapAdd, r.CapDrop).SetEquals(Rules.EffectiveCapabilities(current.Privileged, current.CapAdd, current.CapDrop)); // seuls les droits réels comptent

            if (sameExceptRestart)
            {
                if (r.Restart != current.Restart) await Ok(["update", "--restart", r.Restart, id], "Updating the container", ct);
                return;
            }
            if (DockerInspect.Stack(c) is { } stack)
                throw new OperationException(Msg.F("This container belongs to the stack “{0}”: edit the stack instead.", stack));
            if (DockerInspect.Unsupported(c, image).Count > 0)
                throw new OperationException(Msg.F("This container uses settings that cannot be kept when it is recreated: only its restart policy can be changed here."));

            await RecreateAsync(id, r, name, current.Name!, DockerInspect.Running(c), ct);
        });
    }

    // L'ancien conteneur est arrêté et renommé, le nouveau est créé ; s'il ne peut pas l'être, l'ancien est remis en place.
    async Task RecreateAsync(string id, RunContainerRequest r, string name, string oldName, bool wasRunning, CancellationToken ct)
    {
        var suffix = "-old-" + Guid.NewGuid().ToString("N")[..6];
        var parked = oldName.Length + suffix.Length <= 64 ? oldName + suffix : "old-" + Guid.NewGuid().ToString("N")[..12];

        await EnsureNetworkAsync(r.Network, ct);
        if (wasRunning) await Ok(["stop", id], "Stopping the container", ct);
        await Ok(["rename", id, parked], "Renaming the container", ct);
        try
        {
            await Ok(RunArgs(r, name, start: wasRunning), "Creating the container", ct);
        }
        catch (OperationException failure)
        {
            // Retour en arrière : on retire ce qui a pu être créé, puis l'ancien conteneur reprend son nom et son état.
            try
            {
                await run.RunAsync(Bin, ["rm", "-f", name], ct: ct);
                await Ok(["rename", parked, oldName], "Renaming the container", ct);
                if (wasRunning) await Ok(["start", oldName], "Starting the container", ct);
            }
            catch (OperationException restoreFailure)
            {
                throw new OperationException(Msg.F("The container could not be recreated and the previous one could not be restored ({0}): {1}", restoreFailure.Message, failure.Message));
            }
            throw new OperationException(Msg.F("The container could not be recreated; the previous one was restored. {0}", failure.Message));
        }
        await Ok(["rm", parked], "Deleting the container", ct);
    }

    // ---- Versions des images

    /// <summary>L'image que Docker a sur le NAS sous cette référence, ou null.</summary>
    async Task<LocalImage?> LocalImageAsync(string image, CancellationToken ct)
    {
        if (Rules.ValidateImageRef(image) is not null) return null;
        try { return DockerParser.ParseLocalImage(await Ok(["image", "inspect", "--format", "{{json .}}", image], "Reading the image", ct)); }
        catch (OperationException) { return null; }
    }

    /// <summary>Pour chaque conteneur : l'image demandée, celle qu'il utilise et celle que le NAS a aujourd'hui sous ce nom.</summary>
    public async Task<IReadOnlyList<ContainerImage>> ContainerImagesAsync(CancellationToken ct = default)
    {
        var list = await ContainersAsync(ct);
        if (list.Count == 0) return [];
        var used = DockerParser.ParseContainerImages(await Ok(["inspect", "--type", "container", .. list.Select(c => c.Id)], "Inspecting containers", ct));
        var locals = new Dictionary<string, LocalImage?>(StringComparer.Ordinal);
        var result = new List<ContainerImage>();
        foreach (var c in list)
        {
            var found = used.FirstOrDefault(u => u.ContainerId.StartsWith(c.Id, StringComparison.Ordinal));
            if (found.ContainerId is null) continue; // disparu entre les deux commandes
            if (!locals.TryGetValue(found.Image, out var local)) locals[found.Image] = local = await LocalImageAsync(found.Image, ct);
            result.Add(new(c.Id, c.Name, found.Image, found.ImageId, c.Project, local));
        }
        return result;
    }

    /// <summary>
    /// Télécharge la dernière version de l'image d'un conteneur seul, puis le recrée avec ses réglages (retour à l'ancien si la création
    /// échoue). Renvoie false s'il utilisait déjà cette version. Une image sans registre (construite sur place) n'est pas téléchargée.
    /// </summary>
    public async Task<bool> UpdateContainerImageAsync(string id, CancellationToken ct = default)
    {
        if (Rules.ValidateDockerName(id) is { } e0) throw new OperationException(e0);
        var updated = false;
        await Mutate(async () =>
        {
            // L'image inspectée est celle que le conteneur utilise : ses variables ne sont donc pas reprises comme des réglages.
            var (c, image) = await InspectAsync(id, ct);
            if (DockerInspect.Stack(c) is { } stack)
                throw new OperationException(Msg.F("This container belongs to the stack “{0}”: update the stack instead.", stack));
            if (DockerInspect.Unsupported(c, image).Count > 0)
                throw new OperationException(Msg.F("This container uses settings that cannot be kept when it is recreated: it cannot be updated here."));
            var settings = DockerInspect.Settings(c, image);
            if (settings.Image.Contains('@')) throw new OperationException(Msg.F("This image is pinned to an exact version: there is nothing to update."));
            if (Rules.ValidateRunContainer(settings) is { } e1) throw new OperationException(e1);

            var local = await LocalImageAsync(settings.Image, ct);
            if (local is null or { RepoDigests.Count: > 0 })
            {
                await Ok(["pull", settings.Image], "Downloading the image", ct);
                local = await LocalImageAsync(settings.Image, ct);
            }
            if (local is null) throw new OperationException(Msg.F("The image is no longer on the NAS under this name."));
            if (local.Id == (c.TryGetProperty("Image", out var used) ? used.GetString() : null)) return;

            await RecreateAsync(id, settings, settings.Name!, settings.Name!, DockerInspect.Running(c), ct);
            updated = true;
        });
        return updated;
    }

    /// <summary>
    /// Supprime les anciennes images qu'une mise à jour vient de remplacer. Une image qui porte encore un nom est gardée, et « rmi » est
    /// lancé sans « -f » : Docker refuse tant qu'un conteneur s'en sert. Renvoie le nombre d'images supprimées.
    /// </summary>
    public async Task<int> RemoveReplacedImagesAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        if (ids.Count > 100 || ids.Any(i => !i.StartsWith("sha256:", StringComparison.Ordinal) || Rules.ValidateImageRef(i) is not null))
            throw new OperationException(Msg.F("Invalid image identifier."));
        var removed = 0;
        await Mutate(async () =>
        {
            foreach (var id in ids.Distinct())
            {
                try
                {
                    var tags = (await Ok(["image", "inspect", "--format", "{{json .RepoTags}}", id], "Reading the image", ct)).Trim();
                    if (tags is not ("[]" or "null")) continue;
                    await Ok(["rmi", id], "Deleting the image", ct);
                    removed++;
                }
                catch (OperationException) { } // déjà partie, ou encore utilisée : elle reste
            }
        });
        return removed;
    }

    // ---- Images

    public async Task<IReadOnlyList<ImageInfo>> ImagesAsync(CancellationToken ct = default) =>
        DockerParser.ParseImages(await Ok(["image", "ls", "--format", "{{json .}}"], "Listing images", ct));

    public Task PullImageAsync(string image, CancellationToken ct = default)
    {
        if (Rules.ValidateImageRef(image) is { } e) throw new OperationException(e);
        return Mutate(async () => await Ok(["pull", image], "Downloading the image", ct));
    }

    public Task RemoveImageAsync(string id, CancellationToken ct = default)
    {
        if (Rules.ValidateImageRef(id) is { } e) throw new OperationException(e);
        return Mutate(async () => await Ok(["rmi", id], "Deleting the image", ct));
    }

    /// <summary>Supprime les images sans étiquette (« dangling ») ; renvoie le résumé de docker.</summary>
    public async Task<string> PruneImagesAsync(CancellationToken ct = default)
    {
        var text = "";
        await Mutate(async () => text = await Ok(["image", "prune", "-f"], "Cleaning the images", ct));
        return text.Trim();
    }

    // ---- Volumes et réseaux

    public async Task<IReadOnlyList<DockerVolume>> VolumesAsync(CancellationToken ct = default) =>
        DockerParser.ParseVolumes(await Ok(["volume", "ls", "--format", "{{json .}}"], "Listing volumes", ct));

    public Task CreateVolumeAsync(string name, CancellationToken ct = default)
    {
        if (Rules.ValidateDockerName(name) is { } e) throw new OperationException(e);
        return Mutate(async () => await Ok(["volume", "create", name], "Creating the volume", ct));
    }

    public Task RemoveVolumeAsync(string name, CancellationToken ct = default)
    {
        if (Rules.ValidateDockerName(name) is { } e) throw new OperationException(e);
        return Mutate(async () => await Ok(["volume", "rm", name], "Deleting the volume", ct));
    }

    /// <summary>Les réseaux avec leurs détails ; si « inspect » échoue, la liste simple suffit.</summary>
    public async Task<IReadOnlyList<DockerNetwork>> NetworksAsync(CancellationToken ct = default)
    {
        var list = DockerParser.ParseNetworks(await Ok(["network", "ls", "--format", "{{json .}}"], "Listing networks", ct));
        if (list.Count == 0) return list;
        try { return DockerParser.MergeNetworkDetails(list, await Ok(["network", "inspect", .. list.Select(n => n.Id)], "Inspecting networks", ct)); }
        catch (OperationException) { return list; }
    }

    /// <summary>Arguments de « docker network create » ; rien de ce que l'utilisateur écrit ne peut passer pour une option (tout est validé avant).</summary>
    public static IReadOnlyList<string> NetworkCreateArgs(CreateNetworkRequest r)
    {
        var args = new List<string> { "network", "create", "--driver", r.Driver };
        void Add(string flag, string? v) { if (!string.IsNullOrWhiteSpace(v)) { args.Add(flag); args.Add(v.Trim()); } }
        Add("--subnet", r.Subnet);
        Add("--gateway", r.Gateway);
        Add("--ip-range", r.IpRange);
        if (r.Ipv6) args.Add("--ipv6");
        if (r.Driver != "bridge")
        {
            args.Add("-o"); args.Add($"parent={r.Parent}");
            args.Add("-o"); args.Add($"{r.Driver}_mode={r.Mode}");
        }
        args.Add(r.Name);
        return args;
    }

    public Task CreateNetworkAsync(CreateNetworkRequest r, CancellationToken ct = default)
    {
        if (Rules.ValidateCreateNetwork(r) is { } e) throw new OperationException(e);
        return Mutate(async () => await Ok(NetworkCreateArgs(r), "Creating the network", ct));
    }

    /// <summary>Démarre, arrête ou redémarre le service Docker. L'arrêt coupe aussi l'activation par socket, sinon la prochaine commande relancerait le service.</summary>
    public Task ServiceAsync(string action, CancellationToken ct = default)
    {
        IReadOnlyList<string> args = action switch
        {
            "start" => ["start", "docker.service"],
            "stop" => ["stop", "docker.socket", "docker.service"],
            "restart" => ["restart", "docker.service"],
            _ => throw new OperationException(Msg.F("Unknown action.")),
        };
        return Mutate(async () =>
        {
            CommandResult r;
            try { r = await run.RunAsync("systemctl", args, ct: ct); }
            catch (Win32Exception) { throw new OperationException(Msg.F("systemctl is not available.")); }
            if (r.ExitCode == 0) return;
            var msg = (string.IsNullOrWhiteSpace(r.StdErr) ? r.StdOut : r.StdErr).Trim();
            throw new OperationException(Msg.F("{0} failed: {1}", "Changing the Docker service", msg));
        });
    }

    public Task RemoveNetworkAsync(string name, CancellationToken ct = default)
    {
        if (Rules.ValidateDockerName(name) is { } e) throw new OperationException(e);
        return Mutate(async () => await Ok(["network", "rm", name], "Deleting the network", ct));
    }

    // ---- Stacks Compose

    async Task RequireComposeAsync(CancellationToken ct)
    {
        var s = await StatusAsync(ct);
        if (s.State == DockerState.NotInstalled) throw new OperationException(Msg.F("Docker is not installed."));
        if (s.State == DockerState.Stopped) throw new OperationException(Msg.F("The Docker service is not running."));
        if (s.ComposeVersion is null) throw new OperationException(Msg.F("Docker Compose is not installed (package docker-compose)."));
    }

    public async Task<IReadOnlyList<StackInfo>> StacksAsync(CancellationToken ct = default)
    {
        if (!Directory.Exists(StacksDir)) return [];
        var containers = (await StatusAsync(ct)).State == DockerState.Ready ? await ContainersAsync(ct) : [];
        return Directory.EnumerateDirectories(StacksDir)
            .Select(Path.GetFileName).OfType<string>()
            .Where(n => Rules.ValidateStackName(n) is null && File.Exists(StackFile(n)))
            .Order(StringComparer.Ordinal)
            .Select(n =>
            {
                var mine = containers.Where(c => c.Project == n).ToList();
                return new StackInfo(n, mine.Count(c => c.State == "running"), mine.Count);
            }).ToList();
    }

    public StackContent ReadStack(string name)
    {
        if (Rules.ValidateStackName(name) is { } e) throw new OperationException(e);
        var file = StackFile(name);
        if (!File.Exists(file)) throw new OperationException(Msg.F("Stack “{0}” does not exist.", name));
        return new StackContent(name, File.ReadAllText(file), File.Exists(EnvFile(name)) ? File.ReadAllText(EnvFile(name)) : "");
    }

    /// <summary>
    /// Valide un compose.yml sans rien enregistrer ni démarrer (« docker compose config ») : syntaxe, clés inconnues, types, services et réseaux
    /// référencés, variables. Ne bloque jamais l'édition si Docker ou Compose manquent (<c>Checked</c> = false : l'enregistrement le dira).
    /// Les images absentes du NAS sont signalées en avertissement : elles seront téléchargées au démarrage (ou n'existent pas).
    /// </summary>
    public async Task<StackValidation> ValidateStackAsync(string? name, string content, string? env = null, CancellationToken ct = default)
    {
        if (Rules.ValidateStackContent(content) is { } e) return new(true, e, []);
        if (Rules.ValidateStackEnv(env) is { } ee) return new(true, ee, []);
        if (!string.IsNullOrEmpty(name) && Rules.ValidateStackName(name) is { } en) throw new OperationException(en);
        var status = await StatusAsync(ct);
        if (status.State != DockerState.Ready || status.ComposeVersion is null) return new(false, null, []);

        var project = string.IsNullOrEmpty(name) ? "validation" : name;
        var stackDir = Path.Combine(StacksDir, project);
        var tmpDir = Path.Combine(Path.GetTempPath(), "ursanas-compose-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            var tmp = Path.Combine(tmpDir, "compose.yml");
            await File.WriteAllTextAsync(tmp, content, ct);
            // Les chemins relatifs du fichier (env_file…) se lisent depuis le dossier de la stack, comme à l'exécution.
            var baseArgs = new List<string> { "compose", "-p", project, "--project-directory", Directory.Exists(stackDir) ? stackDir : tmpDir };
            if (env is not null)
            {
                // Le « .env » en cours d'édition remplace celui du disque pour la vérification.
                var tmpEnv = Path.Combine(tmpDir, ".env");
                await File.WriteAllTextAsync(tmpEnv, env, ct);
                baseArgs.AddRange(["--env-file", tmpEnv]);
            }
            baseArgs.AddRange(["-f", tmp]);
            var r = await run.RunAsync(Bin, [.. baseArgs, "config", "-q"], ct: ct);
            if (r.ExitCode != 0) return new(true, (string.IsNullOrWhiteSpace(r.StdErr) ? r.StdOut : r.StdErr).Trim().Replace(tmp, "compose.yml"), []);

            var warnings = new List<string>();
            var images = await run.RunAsync(Bin, [.. baseArgs, "config", "--images"], ct: ct);
            if (images.ExitCode == 0)
                foreach (var image in images.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Take(20))
                {
                    if (Rules.ValidateImageRef(image) is not null) continue; // jamais une valeur douteuse en argument de commande
                    var local = await run.RunAsync(Bin, ["image", "inspect", "--format", "{{.Id}}", image], ct: ct);
                    if (local.ExitCode != 0) warnings.Add(image);
                }
            return new(true, null, warnings);
        }
        finally { try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { } }
    }

    /// <summary>Enregistre le fichier après l'avoir fait valider par « docker compose config » : un fichier invalide n'écrase jamais l'ancien.</summary>
    public Task SaveStackAsync(string name, string content, string? env = null, CancellationToken ct = default)
    {
        if (Rules.ValidateStackName(name) is { } e1) throw new OperationException(e1);
        if (Rules.ValidateStackContent(content) is { } e2) throw new OperationException(e2);
        if (Rules.ValidateStackEnv(env) is { } e3) throw new OperationException(e3);
        return Mutate(async () =>
        {
            await RequireComposeAsync(ct);
            var dir = Path.Combine(StacksDir, name);
            var created = !Directory.Exists(dir);
            Directory.CreateDirectory(dir);
            var tmp = Path.Combine(dir, "compose.yml.new");
            var tmpEnv = Path.Combine(dir, ".env.new");
            await File.WriteAllTextAsync(tmp, content, ct);
            if (env is not null) await File.WriteAllTextAsync(tmpEnv, env, ct);
            try
            {
                // Le « .env » à enregistrer sert à la vérification (variables du compose.yml) ; sans lui, Compose lit celui du dossier.
                string[] envArgs = env is null ? [] : ["--env-file", tmpEnv];
                var r = await run.RunAsync(Bin, ["compose", "-p", name, .. envArgs, "-f", tmp, "config", "-q"], ct: ct);
                if (r.ExitCode != 0)
                    throw new OperationException(Msg.F("The compose file is invalid: {0}", (string.IsNullOrWhiteSpace(r.StdErr) ? r.StdOut : r.StdErr).Trim()));
                if (!OperatingSystem.IsWindows())
                {
                    // peuvent contenir des mots de passe
                    File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
                    if (env is not null) File.SetUnixFileMode(tmpEnv, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
                }
                File.Move(tmp, StackFile(name), overwrite: true);
                if (env is not null)
                {
                    if (string.IsNullOrWhiteSpace(env)) File.Delete(EnvFile(name)); // un « .env » vidé disparaît
                    else File.Move(tmpEnv, EnvFile(name), overwrite: true);
                }
            }
            finally
            {
                if (File.Exists(tmpEnv)) File.Delete(tmpEnv);
                if (File.Exists(tmp)) File.Delete(tmp);
                if (created && !File.Exists(StackFile(name))) Directory.Delete(dir, recursive: true); // un fichier refusé ne laisse pas de dossier vide
            }
        });
    }

    public Task StackActionAsync(string name, string action, CancellationToken ct = default)
    {
        if (Rules.ValidateStackName(name) is { } e) throw new OperationException(e);
        return Mutate(async () =>
        {
            var file = StackFile(name);
            if (!File.Exists(file)) throw new OperationException(Msg.F("Stack “{0}” does not exist.", name));
            await RequireComposeAsync(ct);
            string[] baseArgs = ["compose", "-p", name, "-f", file];
            switch (action)
            {
                case "up": await Ok([.. baseArgs, "up", "-d", "--remove-orphans"], "Starting the stack", ct); break;
                case "down": await Ok([.. baseArgs, "down"], "Stopping the stack", ct); break;
                // Tous les conteneurs sont recréés avec les images du NAS : rien n'est cherché dans les registres (sauf une image absente).
                case "rebuild": await Ok([.. baseArgs, "up", "-d", "--force-recreate", "--remove-orphans"], "Rebuilding the stack", ct); break;
                case "update":
                    await Ok([.. baseArgs, "pull"], "Updating the stack", ct);
                    await Ok([.. baseArgs, "up", "-d", "--remove-orphans"], "Updating the stack", ct);
                    break;
                case "remove":
                    await Ok([.. baseArgs, "down"], "Stopping the stack", ct); // les volumes nommés restent
                    Directory.Delete(Path.Combine(StacksDir, name), recursive: true);
                    break;
                default: throw new OperationException(Msg.F("Unknown action."));
            }
        });
    }
}
