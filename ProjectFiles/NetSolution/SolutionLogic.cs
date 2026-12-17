#region Using directives
using System;
using System.Collections.Generic;
using System.Linq;
using UAManagedCore;
using OpcUa = UAManagedCore.OpcUa;
using FTOptix.UI;
using FTOptix.HMIProject;
using FTOptix.CoreBase;
using FTOptix.NativeUI;
using FTOptix.Retentivity;
using FTOptix.Core;
using FTOptix.NetLogic;
using FTOptix.RAEtherNetIP;
using FTOptix.CommunicationDriver;
using FTOptix.OPCUAServer;
using FTOptix.WebUI;
#endregion

/// <summary>
/// PlcManager runtime logic: builds the flat ListView model (drivers + stations)
/// and exposes the actions used by the PlcManagerDialog.
/// </summary>
public class PlcScreen
{
    public IUANode Owner;
    public IUAObject LogicObject;
    public NodeId SessionRoot;
    private const string LogCategory = "PlcManager";
    private const uint ColorConnected = 0xFF43A047;
    private const uint ColorError = 0xFFE53935;
    private const uint ColorInactive = 0xFF9E9E9E;

    public void Start()
    {
        role = (Owner as IUAObject)?.ObjectType?.BrowseName ?? Owner?.BrowseName ?? "";
        if (role == "PlcManagerDialog")
        {
            lock (managers) managers.Add(this);
            Refresh();
            statusTask = new PeriodicTask(UpdateStationsStatus, 2000, LogicObject);
            statusTask.Start();
        }
        else if (role == "StationDialog" || role == "ConfirmDeleteDialog" || role == "StationTagsDialog" || role == "LiveTagsDialog")
        {
            // the alias is assigned by OpenDialog; read it after the dialog is fully created
            initTask = new DelayedTask(InitDialog, 50, LogicObject);
            initTask.Start();
        }
    }

    private void InitDialog()
    {
        try
        {
            var value = Owner.GetVariable("Target")?.Value?.Value;
            var target = value as NodeId ?? NodeId.Empty;
            var node = target.IsEmpty ? null : InformationModel.Get(target);
            switch (role)
            {
                case "StationDialog":
                    if (node is FTOptix.RAEtherNetIP.Driver)
                        PrepareAddStation(target);
                    else
                        PrepareEditStation(target);
                    break;
                case "ConfirmDeleteDialog":
                    PrepareDeleteStation(target);
                    break;
                case "StationTagsDialog":
                    PrepareTags(target);
                    break;
                case "LiveTagsDialog":
                    PrepareLiveTags(target);
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, $"InitDialog ({role}) failed: {ex}");
        }
    }

    private IUANode Model(string name) => Owner?.Get(name);

    // UI state lives on the dialog that hosts this logic (one instance per session)
    private IUAVariable Var(string name) => Owner?.GetVariable(name);

    private void CloseOwnDialog()
    {
        for (var n = Owner; n != null; n = n.Owner)
            if (n is Dialog d) { d.Close(); return; }
    }

    // after a model change refresh every open PLC Manager screen (all sessions)
    private static void RefreshManagers()
    {
        lock (managers)
            foreach (var m in managers.ToList())
                try { m.Refresh(); } catch { }
    }

    private static readonly List<PlcScreen> managers = new List<PlcScreen>();
    private static readonly HashSet<NodeId> busyStations = new HashSet<NodeId>();
    private static List<NodeId> driverCache;
    private string role;
    private DelayedTask initTask;

    private static bool TryLockStation(NodeId station)
    {
        lock (busyStations)
            return busyStations.Add(station);
    }

    private static void UnlockStation(NodeId station)
    {
        lock (busyStations)
            busyStations.Remove(station);
    }

    public void Stop()
    {
        lock (managers) managers.Remove(this);
        initTask?.Dispose();
        initTask = null;
        statusTask?.Dispose();
        statusTask = null;
        tagsTask?.Dispose();
        tagsTask = null;
    }

    #region Methods exposed to Optix

    public void Refresh()
    {
        try
        {
            var model = GetListModel();
            var driverModel = Model("DriverListModel");
            if (model == null || driverModel == null)
                return;

            model.Children.Clear();
            driverModel.Children.Clear();
            var drivers = GetDrivers();
            if (drivers.Count > 0 && (selectedDriver == null || selectedDriver.IsEmpty || !drivers.Any(d => d.NodeId == selectedDriver)))
                selectedDriver = drivers[0].NodeId;
            int stationsTotal = 0;
            int index = 0;

            foreach (var driver in drivers)
            {
                var stations = driver.GetNodesByType<FTOptix.RAEtherNetIP.Station>().OrderBy(s => s.BrowseName).ToList();
                stationsTotal += stations.Count;
                bool selected = driver.NodeId == selectedDriver;
                string countText = stations.Count == 1 ? "1 station" : $"{stations.Count} stations";

                var driverItem = MakeItem("DriverItem", $"{index++:D4}_Driver");
                driverItem.GetVariable("DriverName").Value = driver.BrowseName;
                driverItem.GetVariable("StationCount").Value = countText;
                driverItem.GetVariable("Expanded").Value = selected;
                driverItem.GetVariable("DriverNode").Value = driver.NodeId;
                SetItem(driverItem, "CardColor", selected ? 0xFF1565C0u : 0xFFFFFFFFu);
                SetItem(driverItem, "CardBorder", selected ? 0xFF1565C0u : 0xFFE2E8F0u);
                SetItem(driverItem, "TitleColor", selected ? 0xFF0D47A1u : 0xFF1F2933u);
                SetItem(driverItem, "SubColor", selected ? 0xFF1565C0u : 0xFF64748Bu);
                SetItem(driverItem, "IconBg", selected ? 0xFFFFFFFFu : 0xFFEEF4FBu);
                driverModel.Add(driverItem);

                if (!selected)
                    continue;

                SetVar("SelDriverName", driver.BrowseName);
                SetVar("SelDriverCount", countText);
                SetVar("SelDriverNode", driver.NodeId);
                SetVar("SelHasStations", stations.Count > 0);
                SetVar("SelNoStations", stations.Count == 0);                foreach (var station in stations)
                {
                    var stationItem = MakeItem("StationItem", $"{index++:D4}_Station");
                    stationItem.GetVariable("StationName").Value = station.BrowseName;
                    stationItem.GetVariable("Route").Value = station.Route;
                    stationItem.GetVariable("StationNode").Value = station.NodeId;
                    stationItem.GetVariable("DriverNode").Value = driver.NodeId;
                    UpdateStationItem(stationItem, station);
                    model.Add(stationItem);
                }
            }
            if (drivers.Count == 0)
            {
                SetVar("SelDriverName", "No RA EtherNet/IP drivers");
                SetVar("SelDriverCount", "");
                SetVar("SelDriverNode", NodeId.Empty);
                SetVar("SelHasStations", false);
                SetVar("SelNoStations", true);
            }

            SetStatus($"List refreshed ({drivers.Count} drivers, {stationsTotal} stations)");
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, $"Refresh failed: {ex}");
            SetStatus("List refresh failed - check the log");
        }
    }

    public void SelectDriver(NodeId driverNode)
    {
        if (driverNode == null || driverNode.IsEmpty)
            return;
        selectedDriver = driverNode;
        Refresh();
    }

    public void ToggleDriver(NodeId driverNode)
    {
        SelectDriver(driverNode);
    }

    public void PrepareAddStation(NodeId driverNode)
    {
        try
        {
            if (!(InformationModel.Get(driverNode) is FTOptix.RAEtherNetIP.Driver driver))
            {
                SetStatus("Add station: driver not found");
                return;
            }
            editDriver = driverNode;
            editStation = NodeId.Empty;
            SetForm(true, $"Add station to {driver.BrowseName}", NextStationName(driver), "192.168.1.10\\Backplane\\0", 30000, false, false, true);
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, $"PrepareAddStation failed: {ex}");
        }
    }

    public void PrepareEditStation(NodeId stationNode)
    {
        try
        {
            if (!(InformationModel.Get(stationNode) is FTOptix.RAEtherNetIP.Station station))
            {
                SetStatus("Edit station: station not found");
                return;
            }
            editDriver = station.Owner.NodeId;
            editStation = stationNode;
            SetForm(false, $"Edit station {station.BrowseName}", station.BrowseName, station.Route,
                (int)station.Timeout, station.UseAlarms, station.EnableExtendedProperties, station.BlockReads);
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, $"PrepareEditStation failed: {ex}");
        }
    }

    public void SaveStation(NodeId dialog)
    {
        try
        {
            string name = (string)Var("FormName").Value ?? "";
            string route = ((string)Var("FormRoute").Value ?? "").Trim();
            int timeout = Var("FormTimeout").Value;
            bool useAlarms = Var("FormUseAlarms").Value;
            bool extended = Var("FormExtendedProperties").Value;
            bool blockReads = Var("FormBlockReads").Value;
            name = name.Trim();

            if (!(InformationModel.Get(editDriver) is FTOptix.RAEtherNetIP.Driver driver))
            {
                SetFormMessage("Driver not found");
                return;
            }
            if (string.IsNullOrEmpty(route))
            {
                SetFormMessage("Route is required");
                return;
            }
            if (timeout < 100)
            {
                SetFormMessage("Timeout must be at least 100 ms");
                return;
            }

            if (editStation == null || editStation.IsEmpty)
            {
                if (string.IsNullOrEmpty(name) || name.IndexOfAny(new[] { '/', '\\', '.', '@', '{', '}' }) >= 0)
                {
                    SetFormMessage("Invalid station name");
                    return;
                }
                if (driver.Get(name) != null)
                {
                    SetFormMessage($"Station '{name}' already exists");
                    return;
                }

                using (var restore = LogicObject.Context.Sessions.ImpersonateRootTemporary())
                {
                    var station = InformationModel.MakeObject<FTOptix.RAEtherNetIP.Station>(name);
                    station.Route = route;
                    station.Timeout = (uint)timeout;
                    station.UseAlarms = useAlarms;
                    station.EnableExtendedProperties = extended;
                    station.BlockReads = blockReads;
                    EnableRuntimeTagImport(driver);
                    driver.Add(station);
                }
                SetStatus($"Station '{name}' added to {driver.BrowseName}");
            }
            else
            {
                if (!(InformationModel.Get(editStation) is FTOptix.RAEtherNetIP.Station station))
                {
                    SetFormMessage("Station not found");
                    return;
                }
                using (var restore = LogicObject.Context.Sessions.ImpersonateRootTemporary())
                {
                    station.Stop();
                    station.Route = route;
                    station.Timeout = (uint)timeout;
                    station.UseAlarms = useAlarms;
                    station.EnableExtendedProperties = extended;
                    station.BlockReads = blockReads;
                    station.Start();
                }
                SetStatus($"Station '{station.BrowseName}' updated");
            }

            RefreshManagers();
            CloseOwnDialog();
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, $"SaveStation failed: {ex}");
            SetFormMessage("Save failed: " + ex.Message);
        }
    }

    public void PrepareDeleteStation(NodeId stationNode)
    {
        var station = InformationModel.Get(stationNode);
        deleteStation = stationNode;
        var msg = Var("ConfirmMessage");
        if (msg != null)
            msg.Value = station == null
                ? "Station not found"
                : $"Delete station '{station.BrowseName}' from {station.Owner?.BrowseName}?\nAll its tags will be removed. This cannot be undone.";
    }

    public void ConfirmDeleteStation(NodeId dialog)
    {
        var target = deleteStation;
        deleteStation = NodeId.Empty;
        try
        {
            var station = target == null || target.IsEmpty ? null : InformationModel.Get(target);
            if (station == null)
                SetStatus("Delete: station not found");
            else if (!TryLockStation(target))
                SetStatus($"Station '{station.BrowseName}' is busy in another session");
            else
            {
                try
                {
                    string name = station.BrowseName;
                    string driverName = station.Owner?.BrowseName;
                    using (var restore = LogicObject.Context.Sessions.ImpersonateRootTemporary())
                    {
                        if (station is FTOptix.RAEtherNetIP.Station s)
                            s.Stop();
                        station.Delete();
                    }
                    SetStatus($"Station '{name}' deleted");
                }
                finally
                {
                    UnlockStation(target);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, $"Delete station failed: {ex}");
            SetStatus("Delete failed - check the log");
        }
        RefreshManagers();
        CloseOwnDialog();
    }

    public void PrepareLiveTags(NodeId stationNode)
    {
        try
        {
            liveStation = InformationModel.Get(stationNode) as FTOptix.RAEtherNetIP.Station;
            expandedLive.Clear();
            SetVar("LiveTitle", liveStation == null ? "Station not found" : $"Live values - {liveStation.Owner?.BrowseName} / {liveStation.BrowseName}");
            SetVar("LiveFilter", "");
            BuildLiveModel();
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, $"PrepareLiveTags failed: {ex}");
        }
    }

    public void ApplyLiveFilter()
    {
        try
        {
            BuildLiveModel();
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, $"ApplyLiveFilter failed: {ex}");
        }
    }

    public void PrepareTags(NodeId stationNode)
    {
        try
        {
            tagsStation = InformationModel.Get(stationNode) as FTOptix.RAEtherNetIP.Station;
            plcItems = null;
            plcPrototypes = null;
            plcEntries = new List<PlcEntry>();
            tagSelection = new Dictionary<string, bool>();
            expandedTags.Clear();
            SetVar("TagsTitle", tagsStation == null ? "Station not found" : $"Tags - {tagsStation.Owner?.BrowseName} / {tagsStation.BrowseName}");
            SetVar("TagsFilter", "");
            BuildTagModel();
            SetTagsMessage(tagsStation == null ? "Station not found" : $"{CountProjectTags()} tags in project. Click 'Browse PLC' to read tags from the controller.");
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, $"PrepareTags failed: {ex}");
        }
    }

    public void BrowsePlc()
    {
        if (tagsStation == null || tagsBusy)
            return;
        tagsBusy = true;
        SetVar("TagsBusy", true);
        SetTagsMessage("Browsing PLC...");
        tagsTask?.Dispose();
        tagsTask = new LongRunningTask(BrowseJob, LogicObject);
        tagsTask.Start();
    }

    public void ApplyTagsFilter()
    {
        SyncSelection();
        BuildTagModel();
    }

    public void SelectAllTags()
    {
        SetVisibleSelection(true);
    }

    public void SelectNoTags()
    {
        SetVisibleSelection(false);
    }

    public void ApplyTagChanges()
    {
        if (tagsStation == null || tagsBusy)
            return;
        if (plcItems == null)
        {
            SetTagsMessage("Browse the PLC first");
            return;
        }
        SyncSelection();
        if (!TryLockStation(tagsStation.NodeId))
        {
            SetTagsMessage("This station is being modified in another session - try again later");
            return;
        }
        tagsBusy = true;
        SetVar("TagsBusy", true);
        SetTagsMessage("Applying changes...");
        tagsTask?.Dispose();
        tagsTask = new LongRunningTask(ImportJob, LogicObject);
        tagsTask.Start();
    }

    #endregion

    #region Tags

    private class PlcEntry
    {
        public string Key;
        public string DataType;
        public string Kind;
        public BasePlcItem Item;
        public int Depth;
        public string Folder = "";
        public List<BasePlcItem> Ancestors = new List<BasePlcItem>();
        public bool HasMembers => Item is StructureInfo s && s.Items != null && s.Items.Length > 0;
    }

    public void ToggleTagExpand(string tagKey)
    {
        if (string.IsNullOrEmpty(tagKey))
            return;
        SyncSelection();
        if (!expandedTags.Remove(tagKey))
            expandedTags.Add(tagKey);
        BuildTagModel();
    }

    private static PlcEntry MakeEntry(BasePlcItem item, string key, int depth)
    {
        switch (item)
        {
            case TagInfo tag:
                return new PlcEntry
                {
                    Key = key,
                    DataType = (InformationModel.Get(tag.DataType)?.BrowseName ?? "-") + ArraySuffix(tag.ArrayDimensions),
                    Kind = tag.ArrayDimensions?.Length > 0 ? "Array" : "Tag",
                    Item = tag,
                    Depth = depth
                };
            case StructureInfo structure:
                return new PlcEntry
                {
                    Key = key,
                    DataType = StructTypeName(structure) + ArraySuffix(structure.ArrayDimensions),
                    Kind = structure.ArrayDimensions?.Length > 0 ? "Structure array" : "Structure",
                    Item = structure,
                    Depth = depth
                };
            default:
                return null;
        }
    }

    private static string ArraySuffix(uint[] dims) =>
        dims != null && dims.Length > 0 ? $"[{string.Join(",", dims)}]" : "";

    private static string StructTypeName(StructureInfo structure)
    {
        // PrototypeId looks like "x-ra/clx/machine_definition#datatype"
        string id = structure.PrototypeId;
        if (!string.IsNullOrEmpty(id))
        {
            int slash = id.LastIndexOf('/');
            int hash = id.IndexOf('#', slash + 1);
            string name = hash > slash ? id.Substring(slash + 1, hash - slash - 1) : id.Substring(slash + 1);
            if (name.Length > 0)
                return name.ToUpperInvariant();
        }
        return InformationModel.Get(structure.DataTypeId)?.BrowseName ?? "Structure";
    }

    private IEnumerable<PlcEntry> ExpandEntry(PlcEntry entry)
    {
        yield return entry;
        if (!entry.HasMembers || !expandedTags.Contains(entry.Key))
            yield break;
        foreach (var member in entry.Item.Items)
        {
            var child = MakeEntry(member, $"{entry.Key}.{MemberName(member)}", entry.Depth + 1);
            if (child == null)
                continue;
            foreach (var e in ExpandEntry(child))
                yield return e;
        }
    }

    private void BrowseJob()
    {
        try
        {
            Struct[] items;
            Struct[] prototypes;
            tagsStation.Browse(out items, out prototypes);
            plcItems = items ?? Array.Empty<Struct>();
            plcPrototypes = prototypes ?? Array.Empty<Struct>();

            var existing = GetProjectTagNames();
            plcEntries = new List<PlcEntry>();
            foreach (var item in plcItems.OfType<BasePlcItem>())
                CollectEntries(item, "", new List<BasePlcItem>());
            foreach (var g in plcEntries.GroupBy(e => e.Folder))
                Log.Info(LogCategory, $"Browse folder '{g.Key}': {g.Count()} tags");
            plcEntries = plcEntries.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase).ToList();
            tagSelection = plcEntries.SelectMany(AllMembers).GroupBy(e => e.Key).ToDictionary(g => g.Key, g => IsFullyInProject(g.First(), existing));

            int missing = existing.Count(n => !tagSelection.ContainsKey(n));
            BuildTagModel();
            SetTagsMessage($"Read {plcEntries.Count} tags from PLC, {existing.Count} in project" +
                (missing > 0 ? $" ({missing} project tags not found in PLC - they will be removed on Apply)" : ""));
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, $"Browse failed: {ex}");
            SetTagsMessage("Browse failed: " + ex.Message);
        }
        finally
        {
            tagsBusy = false;
            SetVar("TagsBusy", false);
        }
    }

    private void CollectEntries(BasePlcItem item, string folder, List<BasePlcItem> ancestors)
    {
        PlcEntry entry = null;
        switch (item)
        {
            case TagInfo tag:
                entry = MakeEntry(tag, SymbolName(tag.TagAttributes, tag.Name?.Name), 0);
                break;
            case StructureInfo structure:
                entry = MakeEntry(structure, SymbolName(structure.TagAttributes, structure.Name?.Name), 0);
                break;
            default:
                if (item.Items != null)
                {
                    string sub = string.IsNullOrEmpty(item.Name?.Name) ? folder : (folder.Length == 0 ? item.Name.Name : folder + "/" + item.Name.Name);
                    var chain = new List<BasePlcItem>(ancestors) { item };
                    foreach (var child in item.Items)
                        CollectEntries(child, sub, chain);
                }
                break;
        }
        if (entry != null)
        {
            entry.Folder = folder;
            entry.Ancestors = ancestors;
            plcEntries.Add(entry);
        }
    }

    private static string MemberName(BasePlcItem member)
    {
        string name = member.Name?.Name;
        if (string.IsNullOrEmpty(name))
        {
            var attrs = (member as TagInfo)?.TagAttributes ?? (member as StructureInfo)?.TagAttributes;
            string symbol = SymbolName(attrs, "?");
            name = symbol.Substring(symbol.LastIndexOf('.') + 1);
        }
        return name;
    }

    private static bool IsSelectable(PlcEntry e) => true;

    // project tags are identified by their PLC SymbolName (same as the Studio TagImporter)
    private static string ProjectName(PlcEntry e) => e.Key;

    private IEnumerable<PlcEntry> AllMembers(PlcEntry entry)
    {
        yield return entry;
        if (!entry.HasMembers)
            yield break;
        foreach (var member in entry.Item.Items)
        {
            var child = MakeEntry(member, $"{entry.Key}.{MemberName(member)}", entry.Depth + 1);
            if (child == null)
                continue;
            foreach (var e in AllMembers(child))
                yield return e;
        }
    }

    private static string SymbolName(TagAttribute[] attributes, string fallback)
    {
        var symbol = attributes?.FirstOrDefault(a => a.Name.Equals("SymbolName", StringComparison.InvariantCultureIgnoreCase));
        return symbol?.Value?.ToString() ?? fallback;
    }

    private void ImportJob()
    {
        try
        {
            bool On(string k) => tagSelection.TryGetValue(k, out bool on) && on;
            var selected = plcEntries.Where(e => On(e.Key)).ToList();
            // structures with only some members checked: imported like the Studio TagImporter (structure with selected members only)
            var partial = new Dictionary<PlcEntry, HashSet<string>>();
            foreach (var root in plcEntries.Where(e => !On(e.Key) && e.HasMembers))
            {
                var keep = new HashSet<string>(AllMembers(root).Where(m => m.Depth > 0 && m.Item is TagInfo && IsTagChecked(m.Key)).Select(m => m.Key));
                if (keep.Count > 0)
                    partial[root] = keep;
            }
            var selectedMembers = partial.Values.SelectMany(k => k).ToList();
            // DEMO stations (Tags not retentive) are not persisted: the driver may create the types at runtime
            var missingTypes = IsRetentive(tagsStation) ? MissingDataTypes(selected.Concat(partial.Keys)) : new List<string>();
            if (missingTypes.Count > 0)
            {
                Log.Warning(LogCategory, $"Import blocked on '{tagsStation.BrowseName}': data types not in project: {string.Join(", ", missingTypes)}");
                SetTagsMessage($"Missing data types: {string.Join(", ", missingTypes.Take(10))} - import them in Studio (ImportTypesForAllStations)");
                return;
            }
            var before = GetProjectTagNames();
            if (restoring)
            {
                // additive: never replace what already exists in the project
                foreach (var e in selected.Concat(partial.Keys).Where(e => before.Contains(e.Key)))
                {
                    var wanted = partial.TryGetValue(e, out var keep) ? keep : new HashSet<string>(AllMembers(e).Where(m => m.Item is TagInfo).Select(m => m.Key));
                    var missing = wanted.Where(k => !before.Contains(k)).ToList();
                    if (missing.Count == 0)
                        Log.Info(LogCategory, $"Restore: '{e.Key}' already in project - skipped");
                    else
                        Log.Warning(LogCategory, $"Restore: structure '{e.Key}' already in project, left unchanged; {missing.Count} saved members missing: {string.Join(", ", missing.Take(10))}");
                }
                selected = selected.Where(e => !before.Contains(e.Key)).ToList();
                foreach (var e in partial.Keys.Where(e => before.Contains(e.Key)).ToList())
                    partial.Remove(e);
                selectedMembers = partial.Values.SelectMany(k => k).ToList();
                if (selected.Count == 0 && partial.Count == 0)
                {
                    Log.Info(LogCategory, "Restore: nothing to add");
                    return;
                }
            }

            using (var restore = LogicObject.Context.Sessions.ImpersonateRootTemporary())
            {
                var tagsFolder = tagsStation.Get("Tags");
                var reconnect = new List<(NodeId link, DynamicLinkMode mode, string key)>();
                foreach (var tag in AllTagVariables(tagsFolder))
                    foreach (var target in tag.InverseRefs.GetNodes(FTOptix.Core.ReferenceTypes.Resolves))
                        if (target is DynamicLink dl)
                            reconnect.Add((dl.NodeId, dl.Mode, RelativePath(tagsFolder, tag)));

                if (!restoring)
                    tagsFolder.Children.Clear();
                var toImport = selected.Concat(partial.Keys).ToList();
                foreach (var e in toImport.Where(e => e.Ancestors.Count == 0))
                    e.Item.Name = e.Key;
                if (toImport.Count > 0)
                    ImportWithFolders(toImport);

                var bySymbol = new Dictionary<string, IUANode>();
                CollectBySymbol(tagsFolder, bySymbol);
                foreach (var kv in partial)
                {
                    if (bySymbol.TryGetValue(kv.Key.Key, out var node) && !before.Contains(kv.Key.Key))
                    {
                        int pruned = PruneMembers(node, kv.Value);
                        Log.Info(LogCategory, $"Partial '{kv.Key.Key}': kept {kv.Value.Count} members, removed {pruned} nodes");
                    }
                    else
                        Log.Warning(LogCategory, $"Partial '{kv.Key.Key}': imported node not found");
                }
                foreach (var e in toImport)
                    Log.Info(LogCategory, $"Imported '{e.Key}' (PLC folder '{e.Folder}') -> Tags/{(bySymbol.TryGetValue(e.Key, out var n) ? RelativePath(tagsFolder, n) : "?")}");

                int relinked = 0;
                foreach (var (link, mode, key) in reconnect)
                {
                    if (InformationModel.Get(link) is DynamicLink dl && tagsFolder.Get(key) is IUAVariable source && dl.Owner is IUAVariable target)
                    {
                        try
                        {
                            target.Stop();
                            dl.Refs.AddReference(FTOptix.Core.ReferenceTypes.Resolves, source);
                            dl.Mode = mode;
                            target.Start();
                            relinked++;
                        }
                        catch
                        {
                            // target detached meanwhile
                        }
                    }
                }
                Log.Info(LogCategory, $"Relinked {relinked}/{reconnect.Count} dynamic links");
            }

            var after = GetProjectTagNames();
            int added = after.Count(n => !before.Contains(n));
            int removed = before.Count(n => !after.Contains(n));
            foreach (var e in plcEntries.SelectMany(AllMembers))
                tagSelection[e.Key] = IsFullyInProject(e, after);
            BuildTagModel();
            SetTagsMessage($"Done: {added} added, {removed} removed, {after.Count} tags in project");
            SetStatus($"Tags of '{tagsStation.BrowseName}' updated: +{added} / -{removed}");
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, $"Tag import failed: {ex}");
            SetTagsMessage("Import failed: " + ex.Message);
        }
        finally
        {
            UnlockStation(tagsStation.NodeId);
            tagsBusy = false;
            SetVar("TagsBusy", false);
        }
    }

    // true when the station Tags folder is listed in the PLC tags retentivity storage (station designed in Studio)
    private static bool IsRetentive(FTOptix.RAEtherNetIP.Station station)
    {
        var tags = station?.Get("Tags");
        var nodes = Project.Current.Get("PlcManager/" + RetentivityStorageName + "/Nodes");
        return tags != null && nodes != null && nodes.Children.OfType<IUAVariable>().Any(p => p.Value?.Value is NodeId id && id == tags.NodeId);
    }

    // structure types (also nested) used by the entries that are not defined in the project for this station
    private List<string> MissingDataTypes(IEnumerable<PlcEntry> entries)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Collect(IUANode n) { if (n == null) return; foreach (var c in n.Children) { known.Add(c.BrowseName); if (!string.IsNullOrEmpty(c.DisplayName?.Text)) known.Add(c.DisplayName.Text); Collect(c); } }
        // Studio TagImporter puts PLC types in <Station>/DataTypes (and VariableTypes); BrowseName may get a suffix
        // ("Machine_Interface1") when the name is already used in another station, DisplayName keeps the PLC name
        Collect(tagsStation.Get("DataTypes"));
        Collect(tagsStation.Get("VariableTypes"));
        Collect(tagsStation.Get("Types"));
        var missing = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
            foreach (var m in AllMembers(e))
                if (m.Item is StructureInfo s)
                {
                    string name = StructTypeName(s);
                    if (!known.Contains(name))
                        missing.Add(name);
                }
        return missing.ToList();
    }

    private static IEnumerable<IUAVariable> AllTagVariables(IUANode node)
    {
        foreach (var child in node.Children)
        {
            if (child is IUAVariable v)
                yield return v;
            foreach (var nested in AllTagVariables(child))
                yield return nested;
        }
    }


    private const int MaxLiveRows = 1000;

    private void BuildLiveModel()
    {
        var model = Model("LiveTagModel");
        if (model == null)
            return;
        model.Children.Clear();
        var tagsFolder = liveStation?.Get("Tags");
        if (tagsFolder == null)
        {
            SetVar("LiveCount", "");
            SetVar("LiveMessage", liveStation == null ? "Station not found" : "No tags in project");
            return;
        }

        string filter = ((string)Var("LiveFilter")?.Value ?? "").Trim();
        var entries = new List<(IUANode Node, int Depth, bool IsGroup, bool Visible)>();
        CollectLive(tagsFolder, tagsFolder, 0, true, entries);
        int leaves = entries.Count(e => !e.IsGroup);
        var shown = filter.Length == 0
            ? entries.Where(e => e.Visible).ToList()
            : entries.Where(e => !e.IsGroup && e.Node.BrowseName.Contains(filter, StringComparison.OrdinalIgnoreCase)).Select(e => (e.Node, Depth: 0, e.IsGroup, e.Visible)).ToList();

        int index = 0;
        foreach (var e in shown.Take(MaxLiveRows))
        {
            var item = MakeItem("LiveTagItem", $"{index++:D5}");
            string key = RelativePath(tagsFolder, e.Node);
            SetItem(item, "TagName", e.Node.BrowseName);
            SetItem(item, "TagKey", key);
            SetItem(item, "HasMembers", e.IsGroup);
            SetItem(item, "ExpandRotation", expandedLive.Contains(key) ? 90f : 0f);
            SetItem(item, "Indent", e.Depth * 18f);
            SetItem(item, "Icon", Resource(e.IsGroup ? "FolderIcon" : "TagIcon"));
            SetItem(item, "NameWeight", (int)(e.IsGroup ? FontWeight.Bold : FontWeight.Normal));
            SetItem(item, "RowColor", e.Depth == 0 ? 0xFFFFFFFFu : 0xFFFAFBFDu);
            if (e.Node is IUAVariable v)
            {
                string type = InformationModel.Get(v.DataType)?.BrowseName ?? "";
                if (v.ArrayDimensions != null && v.ArrayDimensions.Length > 0)
                    type += "[" + string.Join(",", v.ArrayDimensions) + "]";
                SetItem(item, "DataType", type);
            }
            else
                SetItem(item, "DataType", e.IsGroup ? "Structure" : "");
            SetItem(item, "Value", "");
            model.Add(item);
            if (!e.IsGroup && e.Node is IUAVariable tag)
                item.GetVariable("Value")?.SetDynamicLink(tag, DynamicLinkMode.Read);
        }
        SetVar("LiveCount", $"Showing {Math.Min(shown.Count, MaxLiveRows)} of {entries.Count}  \u00B7  Tags: {leaves}" + (shown.Count > MaxLiveRows ? "  \u00B7  refine the filter" : ""));
        SetVar("LiveMessage", "Values are linked to the tags and update while the dialog is open");
    }

    private void CollectLive(IUANode root, IUANode node, int depth, bool visible, List<(IUANode, int, bool, bool)> result)
    {
        foreach (var child in node.Children.OrderBy(c => c.BrowseName))
        {
            if (child is Folder || child is FTOptix.CommunicationDriver.TagStructure)
            {
                result.Add((child, depth, true, visible));
                CollectLive(root, child, depth + 1, visible && expandedLive.Contains(RelativePath(root, child)), result);
            }
            else if (child is FTOptix.CommunicationDriver.Tag)
                result.Add((child, depth, false, visible));
        }
    }

    private readonly HashSet<string> expandedLive = new HashSet<string>();

    public void ToggleLiveExpand(string tagKey)
    {
        try
        {
            if (string.IsNullOrEmpty(tagKey))
                return;
            if (!expandedLive.Remove(tagKey))
                expandedLive.Add(tagKey);
            BuildLiveModel();
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, $"ToggleLiveExpand failed: {ex}");
        }
    }

    private static string RelativePath(IUANode root, IUANode node)
    {
        var parts = new List<string>();
        for (var n = node; n != null && n.NodeId != root.NodeId; n = n.Owner)
            parts.Insert(0, n.BrowseName);
        return string.Join("/", parts);
    }

    // TEST 1: pass the original PLC folder items (e.g. "Controller Tags") containing only the selected tags,
    // so the driver can create the same folder structure as the Studio TagImporter
    private void ImportWithFolders(List<PlcEntry> toImport)
    {
        // Struct.GetHashCode hashes values (may contain null) -> compare by reference
        var byRef = ReferenceEqualityComparer.Instance;
        var keepIds = new HashSet<object>(toImport.SelectMany(e => e.Ancestors.Append(e.Item)), byRef);
        var originals = new Dictionary<object, (BasePlcItem folder, BasePlcItem[] items)>(byRef);
        foreach (var folder in toImport.SelectMany(e => e.Ancestors))
        {
            if (originals.ContainsKey(folder))
                continue;
            originals[folder] = (folder, folder.Items);
            folder.Items = folder.Items.Where(c => keepIds.Contains(c)).ToArray();
        }
        try
        {
            var roots = new List<BasePlcItem>();
            var seen = new HashSet<object>(byRef);
            foreach (var e in toImport)
            {
                var r = e.Ancestors.Count > 0 ? e.Ancestors[0] : e.Item;
                if (seen.Add(r))
                    roots.Add(r);
            }
            foreach (var r in roots)
                Log.Info(LogCategory, $"Import root '{r.Name?.Name}' ({r.GetType().Name}), children={r.Items?.Length}");
            tagsStation.Import(roots.Select(r => (Struct)r).ToArray(), plcPrototypes);
        }
        finally
        {
            foreach (var v in originals.Values)
                v.folder.Items = v.items;
        }
    }

    // SymbolNames of every tag / tag structure in the station
    private HashSet<string> GetProjectTagNames()
    {
        var map = new Dictionary<string, IUANode>();
        var tagsFolder = tagsStation?.Get("Tags");
        if (tagsFolder != null)
            CollectBySymbol(tagsFolder, map);
        return new HashSet<string>(map.Keys);
    }

    private static void CollectBySymbol(IUANode node, Dictionary<string, IUANode> result)
    {
        foreach (var child in node.Children)
        {
            if (child is Folder)
                CollectBySymbol(child, result);
            else if (child is FTOptix.CommunicationDriver.Tag || child is FTOptix.CommunicationDriver.TagStructure)
            {
                string sym = child.GetVariable("SymbolName")?.Value;
                if (!string.IsNullOrEmpty(sym))
                    result[sym] = child;
                CollectBySymbol(child, result);
            }
        }
    }

    // a tag counts as checked when it (or, for structures, every member tag) exists in the project
    private bool IsFullyInProject(PlcEntry e, HashSet<string> existing)
    {
        if (!existing.Contains(e.Key))
            return false;
        return AllMembers(e).Where(m => m.Item is TagInfo).All(m => existing.Contains(m.Key));
    }

    // removes member tags/structures that are not selected (keeps helper variables like BlockRead/OriginalTypeId)
    private static int PruneMembers(IUANode structure, HashSet<string> keep)
    {
        int removed = 0;
        foreach (var child in structure.Children.ToList())
        {
            if (!(child is FTOptix.CommunicationDriver.Tag || child is FTOptix.CommunicationDriver.TagStructure))
                continue;
            string sym = child.GetVariable("SymbolName")?.Value ?? "";
            if (keep.Contains(sym))
                continue;
            if (child is FTOptix.CommunicationDriver.TagStructure && keep.Any(k => k.StartsWith(sym + ".")))
            {
                removed += PruneMembers(child, keep);
                continue;
            }
            child.Delete();
            removed++;
        }
        return removed;
    }

    private int CountProjectTags() => GetProjectTagNames().Count;

    private void BuildTagModel()
    {
        var model = Model("TagListModel");
        if (model == null)
            return;
        model.Children.Clear();
        if (plcEntries == null || plcEntries.Count == 0)
        {
            SetVar("TagsCount", "");
            return;
        }

        string filter = ((string)Var("TagsFilter")?.Value ?? "").Trim();
        var existing = GetProjectTagNames();
        var visible = plcEntries.Where(e => filter.Length == 0 || e.Key.Contains(filter, StringComparison.OrdinalIgnoreCase)
                                             || e.DataType.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        int index = 0;
        var rows = new List<(PlcEntry Entry, string Folder, int Depth)>();
        var emitted = new HashSet<string>();
        bool filtering = filter.Length > 0;
        foreach (var g in visible.GroupBy(e => e.Folder).OrderBy(g => g.Key == "Controller Tags" ? "" : g.Key, StringComparer.OrdinalIgnoreCase))
        {
            var parts = string.IsNullOrEmpty(g.Key) ? Array.Empty<string>() : g.Key.Split('/');
            bool open = true;
            for (int i = 0; i < parts.Length; i++)
            {
                string path = FolderKey(string.Join("/", parts.Take(i + 1)));
                if (open && emitted.Add(path))
                    rows.Add((null, path, i));
                open = open && (filtering || expandedTags.Contains(path));
            }
            if (!open)
                continue;
            foreach (var e in g.SelectMany(ExpandEntry))
                rows.Add((e, null, parts.Length + e.Depth));
        }
        foreach (var row in rows.Take(MaxTagRows))
        {
            if (row.Entry == null)
            {
                AddFolderRow(model, $"{index++:D5}", row.Folder, row.Depth, existing);
                continue;
            }
            var e = row.Entry;
            var item = MakeItem("TagItem", $"{index++:D5}");
            item.GetVariable("TagName").Value = DisplayName(e);
            item.GetVariable("TagKey").Value = e.Key;
            item.GetVariable("DataType").Value = e.DataType;
            item.GetVariable("Kind").Value = e.Kind;
            item.GetVariable("Indent").Value = row.Depth * 18f;
            item.GetVariable("Expander").Value = e.HasMembers ? (expandedTags.Contains(e.Key) ? "-" : "+") : "";
            item.GetVariable("HasMembers").Value = e.HasMembers;
            SetItem(item, "Icon", Resource(e.Item is StructureInfo ? "FolderIcon" : "TagIcon"));
            SetItem(item, "IsStructure", e.Item is StructureInfo);
            SetItem(item, "NameWeight", (int)(e.Item is StructureInfo ? FontWeight.Bold : FontWeight.Normal));
            SetItem(item, "ExpandRotation", expandedTags.Contains(e.Key) ? 90f : 0f);
            SetItem(item, "KindColor", e.Kind.StartsWith("Structure") ? 0xFF6A1B9Au : e.Kind == "Array" ? 0xFFEF6C00u : 0xFF1565C0u);
            SetItem(item, "KindBg", e.Kind.StartsWith("Structure") ? 0xFFF3E5F5u : e.Kind == "Array" ? 0xFFFFF3E0u : 0xFFE3F2FDu);
            SetItem(item, "RowColor", e.Depth == 0 ? 0xFFFFFFFFu : 0xFFFAFBFDu);
            SetItem(item, "NameColor", e.Depth == 0 ? 0xFF1A1A1Au : 0xFF455A64u);
            SetItem(item, "IsInProject", existing.Contains(ProjectName(e)));
            item.GetVariable("Selectable").Value = IsSelectable(e);
            SetItem(item, "NameWidth", Math.Max(120f, 380f - row.Depth * 18f));
            item.GetVariable("Checked").Value = IsTagChecked(e.Key);
            if (e.HasMembers)
            {
                var key = e.Key;
                item.GetVariable("Checked").VariableChange += (s, a) => OnStructureChecked(key, (bool)a.NewValue);
            }
            item.GetVariable("InProject").Value = existing.Contains(ProjectName(e)) ? "In project" : "";
            model.Add(item);
        }
        int selected = tagSelection.Count(kv => kv.Value);
        SetVar("TagsCount", $"Showing {Math.Min(visible.Count, MaxTagRows)} of {visible.Count} (PLC: {plcEntries.Count})  \u00B7  Selected: {selected}" +
            (visible.Count > MaxTagRows ? "  \u00B7  refine the filter" : ""));
        SetVar("TagsAllChecked", selected > 0 && selected >= visible.Count);
    }

    private const string FolderPrefix = "@";
    private static string FolderKey(string path) => FolderPrefix + path;

    // program-scoped symbols ("Program:Main.Tag") are shown inside the program folder as "Tag"
    private static string DisplayName(PlcEntry e)
    {
        if (e.Depth > 0)
            return e.Key.Substring(e.Key.LastIndexOf('.') + 1);
        if (e.Key.StartsWith("Program:") && e.Key.IndexOf('.') > 0)
            return e.Key.Substring(e.Key.IndexOf('.') + 1);
        return e.Key;
    }

    private IEnumerable<PlcEntry> EntriesInFolder(string folderKey)
    {
        string path = folderKey.Substring(FolderPrefix.Length);
        return plcEntries.Where(e => e.Folder == path || e.Folder.StartsWith(path + "/"));
    }

    private void AddFolderRow(IUANode model, string browseName, string folderKey, int depth, HashSet<string> existing)
    {
        var inFolder = EntriesInFolder(folderKey).ToList();
        string name = folderKey.Substring(folderKey.LastIndexOf('/') + 1).TrimStart('@');
        bool open = expandedTags.Contains(folderKey) || ((string)Var("TagsFilter")?.Value ?? "").Trim().Length > 0;
        var item = MakeItem("TagItem", browseName);
        item.GetVariable("TagName").Value = name;
        item.GetVariable("TagKey").Value = folderKey;
        item.GetVariable("DataType").Value = "";
        item.GetVariable("Kind").Value = "Folder";
        item.GetVariable("Indent").Value = depth * 18f;
        item.GetVariable("Expander").Value = open ? "-" : "+";
        item.GetVariable("HasMembers").Value = true;
        SetItem(item, "Icon", Resource("FolderIcon"));
        SetItem(item, "IsStructure", true);
        SetItem(item, "NameWeight", (int)FontWeight.Bold);
        SetItem(item, "ExpandRotation", open ? 90f : 0f);
        SetItem(item, "KindColor", 0xFF455A64u);
        SetItem(item, "KindBg", 0xFFECEFF1u);
        SetItem(item, "RowColor", 0xFFF5F7FAu);
        SetItem(item, "NameColor", 0xFF1A1A1Au);
        int inProject = inFolder.Count(e => existing.Contains(e.Key));
        SetItem(item, "IsInProject", inProject > 0);
        item.GetVariable("Selectable").Value = true;
        SetItem(item, "NameWidth", Math.Max(120f, 380f - depth * 18f));
        item.GetVariable("Checked").Value = inFolder.Count > 0 && inFolder.All(e => IsTagChecked(e.Key));
        item.GetVariable("Checked").VariableChange += (s, a) => OnFolderChecked(folderKey, (bool)a.NewValue);
        item.GetVariable("InProject").Value = inProject > 0 ? $"{inProject} in project" : "";
        model.Add(item);
    }

    // checking a folder checks/unchecks every tag inside it (and inside its sub-folders)
    private void OnFolderChecked(string folderKey, bool value)
    {
        try
        {
            var keys = new HashSet<string>();
            foreach (var e in EntriesInFolder(folderKey))
                foreach (var m in AllMembers(e))
                {
                    tagSelection[m.Key] = value;
                    keys.Add(m.Key);
                }
            string path = folderKey + "/";
            var model = Model("TagListModel");
            if (model == null)
                return;
            foreach (var item in model.Children.OfType<IUAObject>())
            {
                string k = item.GetVariable("TagKey")?.Value;
                if (k != null && (keys.Contains(k) || k.StartsWith(path)) && (bool)item.GetVariable("Checked").Value != value)
                    item.GetVariable("Checked").Value = value;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(LogCategory, $"OnFolderChecked: {ex.Message}");
        }
    }

    // a member is checked when it or the nearest explicitly set ancestor is checked
    private bool IsTagChecked(string key)
    {
        for (var k = key; ; )
        {
            if (tagSelection.TryGetValue(k, out bool on))
                return on;
            int i = k.LastIndexOf('.');
            if (i <= 0)
                return false;
            k = k.Substring(0, i);
        }
    }

    // checking a structure checks/unchecks everything inside it
    private void OnStructureChecked(string key, bool value)
    {
        try
        {
            tagSelection[key] = value;
            foreach (var k in tagSelection.Keys.Where(k => k.StartsWith(key + ".")).ToList())
                tagSelection[k] = value;
            var model = Model("TagListModel");
            if (model == null)
                return;
            foreach (var item in model.Children.OfType<IUAObject>())
            {
                string k = item.GetVariable("TagKey")?.Value;
                if (k != null && k.StartsWith(key + ".") && (bool)item.GetVariable("Checked").Value != value)
                    item.GetVariable("Checked").Value = value;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(LogCategory, $"OnStructureChecked: {ex.Message}");
        }
    }

    private void SyncSelection()
    {
        var model = Model("TagListModel");
        if (model == null || tagSelection == null)
            return;
        foreach (var item in model.Children.OfType<IUAObject>())
        {
            string key = item.GetVariable("TagKey")?.Value;
            if (key != null && !key.StartsWith(FolderPrefix))
                tagSelection[key] = item.GetVariable("Checked").Value;
        }
    }

    private void SetVisibleSelection(bool value)
    {
        var model = Model("TagListModel");
        if (model == null)
            return;
        foreach (var item in model.Children.OfType<IUAObject>())
            item.GetVariable("Checked").Value = value;
        SyncSelection();
        BuildTagModel();
    }

    private void SetTagsMessage(string message)
    {
        Log.Info(LogCategory, "Tags: " + message);
        SetVar("TagsMessage", message);
    }

    // resource bank: PlcManager/Resources holds every file used only from code (ResourceUri variables),
    // so the files are referenced by the project and travel with the library
    public const string ResourcesPath = "PlcManager/Resources";

    private static UAValue Resource(string name)
    {
        var v = Project.Current.GetVariable(ResourcesPath + "/" + name);
        if (v == null)
            Log.Warning(LogCategory, $"Resource '{ResourcesPath}/{name}' not found");
        return v?.Value ?? new UAValue("");
    }

    private static void SetItem(IUAObject item, string name, UAValue value)
    {
        var v = item.GetVariable(name);
        if (v != null)
            v.Value = value;
    }

    private void SetVar(string name, UAValue value)
    {
        var v = Var(name);
        if (v != null)
            v.Value = value;
    }

    #endregion

    #region Helpers

    private void SetForm(bool isNew, string title, string name, string route, int timeout, bool useAlarms, bool extended, bool blockReads)
    {
        Var("FormIsNew").Value = isNew;
        Var("FormTitle").Value = title;
        Var("FormName").Value = name;
        Var("FormRoute").Value = route ?? "";
        Var("FormTimeout").Value = timeout;
        Var("FormUseAlarms").Value = useAlarms;
        Var("FormExtendedProperties").Value = extended;
        Var("FormBlockReads").Value = blockReads;
        SetFormMessage("");
    }

    private void SetFormMessage(string message)
    {
        if (!string.IsNullOrEmpty(message))
            Log.Warning(LogCategory, "Station form: " + message);
        Var("FormMessage").Value = message;
    }

    private static string NextStationName(IUANode driver)
    {
        int i = 1;
        while (driver.Get($"Station{i}") != null)
            i++;
        return $"Station{i}";
    }

    private static void EnableRuntimeTagImport(FTOptix.RAEtherNetIP.Driver driver)
    {
        var allow = driver.GetVariable("AllowRuntimeTagImport");
        if (allow == null || (bool)allow.Value)
            return;
        driver.Stop();
        allow.Value = true;
        driver.Start();
    }


    private List<FTOptix.RAEtherNetIP.Driver> GetDrivers()
    {
        if (driverCache == null)
        {
            driverCache = new List<NodeId>();
            FindDrivers(Project.Current, driverCache);
            Log.Info(LogCategory, $"Driver scan: {driverCache.Count} RA EtherNet/IP drivers found");
        }
        return driverCache.Select(id => InformationModel.Get(id) as FTOptix.RAEtherNetIP.Driver).Where(d => d != null).ToList();
    }

    private static void FindDrivers(IUANode node, List<NodeId> result)
    {
        foreach (var child in node.Children)
        {
            if (child is FTOptix.RAEtherNetIP.Driver)
                result.Add(child.NodeId);
            else if (child is IUAObject && !(child is FTOptix.RAEtherNetIP.Station))
                FindDrivers(child, result);
        }
    }

    private IUAObject MakeItem(string typeName, string browseName)
    {
        var type = Owner.Get($"Types/Data/{typeName}") ?? Project.Current.Get($"PlcManager/Types/Data/{typeName}");
        var item = InformationModel.MakeObject(browseName, type.NodeId);
        return item;
    }

    private IUANode GetListModel()
    {
        var model = Model("ListModel");
        if (model == null)
            Log.Error(LogCategory, "PlcManager/ListModel not found");
        return model;
    }

    private static void UpdateStationItem(IUAObject stationItem, FTOptix.RAEtherNetIP.Station station)
    {
        uint color = station.OperationCode switch
        {
            CommunicationOperationCode.Connected => ColorConnected,
            CommunicationOperationCode.Error => ColorError,
            _ => ColorInactive
        };
        stationItem.GetVariable("StatusColor").Value = color;

        string controller = "-";
        var statusVars = station.Get("StationStatusVariables");
        if (statusVars != null && station.OperationCode == CommunicationOperationCode.Connected)
        {
            string catalog = statusVars.GetVariable("CatalogNumber")?.Value;
            uint major = statusVars.GetVariable("MajorRev")?.Value ?? 0u;
            uint minor = statusVars.GetVariable("MinorRev")?.Value ?? 0u;
            if (!string.IsNullOrEmpty(catalog))
                controller = $"{catalog} / {major}.{minor:D3}";
        }
        stationItem.GetVariable("Controller").Value = controller;
    }

    private void UpdateStationsStatus()
    {
        try
        {
            // dialog closed: stop this screen instead of polling a deleted node
            if (Owner == null || InformationModel.Get(Owner.NodeId) == null)
            {
                lock (managers) managers.Remove(this);
                statusTask?.Cancel();
                return;
            }
            var model = Model("ListModel");
            if (model == null)
                return;
            foreach (var item in model.Children.OfType<IUAObject>().Where(x => x.GetVariable("StationNode") != null))
            {
                if (InformationModel.Get((NodeId)item.GetVariable("StationNode").Value) is FTOptix.RAEtherNetIP.Station station)
                    UpdateStationItem(item, station);
            }
        }
        catch (Exception ex)
        {
            Log.Warning(LogCategory, $"Status update failed: {ex.Message}");
        }
    }

    private void SetStatus(string message)
    {
        Log.Info(LogCategory, message);
        var own = Var("StatusMessage");
        if (own != null)
        {
            own.Value = message;
            return;
        }
        // dialogs report to the manager screen of their own session
        lock (managers)
            foreach (var m in managers.Where(m => m.SessionRoot == SessionRoot))
                m.Var("StatusMessage")?.SetValue(message);
    }

    #endregion

    #region Retentivity download

    public const string RetentivityStorageName = "PlcTagsRetentivityStorage";

    // paths from the resource bank: RetentivityFile (storage in ApplicationFiles), DownloadFile (copy offered to the browser)
    private static string ResourcePath(string name)
    {
        string raw = Resource(name).Value?.ToString();
        return string.IsNullOrEmpty(raw) ? null : new ResourceUri(raw).Uri;
    }

    // copies ApplicationFiles/PlcTagsRetentivityStorage.db + .db-wal (open by the runtime) to ProjectFiles/PlcManagerExport
    // and merges them into a single .db with a SQLite checkpoint on the copy (the live storage is never touched).
    // The storage runs in WAL mode: recent changes live only in the -wal file until a checkpoint.
    // The button then calls {Session}.DownloadFile on the .db (web client only)
    public void PrepareRetentivityDownload()
    {
        try
        {
            string source = ResourcePath("RetentivityFile");
            string target = ResourcePath("DownloadFile");
            if (source == null || target == null)
            {
                SetStatus($"Download: RetentivityFile / DownloadFile missing in {ResourcesPath}");
                return;
            }
            if (!System.IO.File.Exists(source))
            {
                SetStatus($"Download: {RetentivityStorageName}.db not found");
                Log.Warning(LogCategory, $"Retentivity file not found: {source}");
                return;
            }
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target));
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                System.IO.File.Delete(target + suffix);
            CopyShared(source, target);
            if (System.IO.File.Exists(source + "-wal"))
                CopyShared(source + "-wal", target + "-wal");
            Sqlite.Checkpoint(target);
            foreach (var suffix in new[] { "-wal", "-shm" })
                System.IO.File.Delete(target + suffix);
            Log.Info(LogCategory, $"Retentivity merged for download: {target} ({new System.IO.FileInfo(target).Length} bytes)");
            SetStatus($"Downloading {RetentivityStorageName}.db");
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, $"Retentivity download failed: {ex}");
            SetStatus("Download failed: " + ex.Message);
        }
    }

    private static void CopyShared(string source, string target)
    {
        // the storage is open by the runtime: read with shared access
        using (var src = new System.IO.FileStream(source, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
        using (var dst = new System.IO.FileStream(target, System.IO.FileMode.Create, System.IO.FileAccess.Write))
            src.CopyTo(dst);
    }

    // minimal access to the Windows built-in SQLite (winsqlite3.dll): merge the -wal into the .db
    private static class Sqlite
    {
        [System.Runtime.InteropServices.DllImport("winsqlite3.dll", CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
        private static extern int sqlite3_open_v2(string filename, out IntPtr db, int flags, IntPtr vfs);
        [System.Runtime.InteropServices.DllImport("winsqlite3.dll", CharSet = System.Runtime.InteropServices.CharSet.Ansi)]
        private static extern int sqlite3_exec(IntPtr db, string sql, IntPtr callback, IntPtr arg, IntPtr errmsg);
        [System.Runtime.InteropServices.DllImport("winsqlite3.dll")]
        private static extern int sqlite3_close(IntPtr db);

        private const int OpenReadWrite = 2;

        public static void Checkpoint(string file)
        {
            int rc = sqlite3_open_v2(file, out IntPtr db, OpenReadWrite, IntPtr.Zero);
            try
            {
                if (rc != 0)
                    throw new InvalidOperationException($"sqlite open failed ({rc})");
                rc = sqlite3_exec(db, "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode=DELETE;", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                if (rc != 0)
                    throw new InvalidOperationException($"sqlite checkpoint failed ({rc})");
            }
            finally
            {
                if (db != IntPtr.Zero)
                    sqlite3_close(db);
            }
        }
    }

    #endregion

    private PeriodicTask statusTask;
    private NodeId selectedDriver = NodeId.Empty;
    private NodeId editDriver = NodeId.Empty;
    private NodeId editStation = NodeId.Empty;
    private NodeId deleteStation = NodeId.Empty;
    private const int MaxTagRows = 1000;
    private FTOptix.RAEtherNetIP.Station tagsStation;
    private Struct[] plcItems;
    private Struct[] plcPrototypes;
    private List<PlcEntry> plcEntries = new List<PlcEntry>();
    private Dictionary<string, bool> tagSelection = new Dictionary<string, bool>();
    private LongRunningTask tagsTask;
    private FTOptix.RAEtherNetIP.Station liveStation;
    private volatile bool tagsBusy;
    private bool restoring;
    private readonly HashSet<string> expandedTags = new HashSet<string>();
}

/// <summary>
/// Single global NetLogic. Every method receives the NodeId of the calling UI node;
/// the owning Dialog instance (per session) holds the state.
/// </summary>
public class SolutionLogic : BaseNetLogic
{
    private static readonly string[] Roles = { "PlcManagerDialog", "StationDialog", "ConfirmDeleteDialog", "StationTagsDialog", "LiveTagsDialog" };
    private static readonly Dictionary<NodeId, PlcScreen> screens = new Dictionary<NodeId, PlcScreen>();

    public override void Stop()
    {
        lock (screens)
        {
            foreach (var s in screens.Values) try { s.Stop(); } catch { }
            screens.Clear();
        }
    }

    private static string RoleOf(IUANode n) => (n as IUAObject)?.ObjectType?.BrowseName ?? "";

    private static IUANode SessionRootOf(IUANode node)
    {
        for (var n = node; n != null; n = n.Owner)
            if (n.BrowseName == "UIRoot")
                return n;
        return null;
    }

    private static void Cleanup()
    {
        lock (screens)
            foreach (var key in screens.Keys.ToList())
                if (InformationModel.Get(key) == null)
                {
                    try { screens[key].Stop(); } catch { }
                    screens.Remove(key);
                }
    }

    private PlcScreen Attach(IUANode dialog)
    {
        lock (screens)
        {
            if (screens.TryGetValue(dialog.NodeId, out var s))
                return s;
            s = new PlcScreen { Owner = dialog, LogicObject = LogicObject, SessionRoot = SessionRootOf(dialog)?.NodeId ?? NodeId.Empty };
            screens[dialog.NodeId] = s;
            s.Start();
            return s;
        }
    }

    // caller -> Dialog instance of its session
    private PlcScreen Screen(NodeId caller)
    {
        var node = caller == null || caller.IsEmpty ? null : InformationModel.Get(caller);
        for (var n = node; n != null; n = n.Owner)
            if (Roles.Contains(RoleOf(n)))
                return Attach(n);
        Log.Warning("PlcManager", $"No PlcManager dialog found for caller {caller}");
        return null;
    }

    private static void FindDialogs(IUANode node, List<IUANode> result, int depth)
    {
        if (depth > 3)
            return;
        foreach (var child in node.Children)
        {
            if (Roles.Contains(RoleOf(child)))
                result.Add(child);
            else if (child is IUAObject)
                FindDialogs(child, result, depth + 1);
        }
    }

    /// <summary>Call after OpenDialog with the opener NodeId: attaches newly opened dialogs of the same session.</summary>
    [ExportMethod]
    public void InitScreens(NodeId caller)
    {
        try
        {
            Cleanup();
            var node = InformationModel.Get(caller);
            var root = node == null ? null : SessionRootOf(node);
            if (root == null)
            {
                Log.Warning("PlcManager", $"InitScreens: UIRoot not found for {caller}");
                return;
            }
            var found = new List<IUANode>();
            FindDialogs(root, found, 0);
            foreach (var d in found)
                Attach(d);
        }
        catch (Exception ex)
        {
            Log.Error("PlcManager", $"InitScreens failed: {ex}");
        }
    }

    [ExportMethod] public void Refresh(NodeId caller) => Screen(caller)?.Refresh();
    [ExportMethod] public void SelectDriver(NodeId caller, NodeId driverNode) => Screen(caller)?.SelectDriver(driverNode);
    [ExportMethod] public void SaveStation(NodeId caller, NodeId dialog) => Screen(caller)?.SaveStation(caller);
    [ExportMethod] public void ConfirmDeleteStation(NodeId caller, NodeId dialog) => Screen(caller)?.ConfirmDeleteStation(caller);
    [ExportMethod] public void ApplyLiveFilter(NodeId caller) => Screen(caller)?.ApplyLiveFilter();
    [ExportMethod] public void ToggleLiveExpand(NodeId caller, string tagKey) => Screen(caller)?.ToggleLiveExpand(tagKey);
    [ExportMethod] public void BrowsePlc(NodeId caller) => Screen(caller)?.BrowsePlc();
    [ExportMethod] public void ApplyTagsFilter(NodeId caller) => Screen(caller)?.ApplyTagsFilter();
    [ExportMethod] public void SelectAllTags(NodeId caller) => Screen(caller)?.SelectAllTags();
    [ExportMethod] public void SelectNoTags(NodeId caller) => Screen(caller)?.SelectNoTags();
    [ExportMethod] public void PrepareRetentivityDownload(NodeId caller) => Screen(caller)?.PrepareRetentivityDownload();
    [ExportMethod] public void ApplyTagChanges(NodeId caller) => Screen(caller)?.ApplyTagChanges();
    [ExportMethod] public void ToggleTagExpand(NodeId caller, string tagKey) => Screen(caller)?.ToggleTagExpand(tagKey);
}

