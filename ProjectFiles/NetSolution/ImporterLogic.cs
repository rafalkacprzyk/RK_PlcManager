#region Using directives
using System;
using UAManagedCore;
using OpcUa = UAManagedCore.OpcUa;
using FTOptix.UI;
using FTOptix.HMIProject;
using FTOptix.RAEtherNetIP;
using FTOptix.OPCUAServer;
using FTOptix.NetLogic;
using FTOptix.NativeUI;
using FTOptix.Retentivity;
using FTOptix.CoreBase;
using FTOptix.CommunicationDriver;
using FTOptix.Core;
using FTOptix.WebUI;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static UAManagedCore.TagImporterAPI;
#endregion

/// <summary>
/// Design-time: online import of PLC data types for all RA stations; station Tags folders are added to retentivity.
/// Existing tags are never deleted.
/// </summary>
public class ImporterLogic : BaseNetLogic
{
    private const string LogCategory = "ImporterLogic";

    private void EnsureTagImporter(Station station)
    {
        if (station.Get(nameof(FTOptix.RAEtherNetIP.TagImporter)) != null)
            return;
        var tagImporter = LogicObject.Context.NodeFactory.MakeObject(
            nodeId: NodeId.Random(Project.Current.Context.GetNamespaceIndex($"{Project.Current.BrowseName}_Design")),
            browseName: nameof(FTOptix.RAEtherNetIP.TagImporter),
            objectTypeNodeId: ResolveTagImporterType(),
            modellingRule: NamingRuleType.None);
        station.Add(tagImporter);
        station.TagImporter.Mode = FetchMode.Online;
        station.TagImporter.Source = ProjectSource.Studio5000LogixDesigner;
        Log.Info(LogCategory, $"TagImporter added to {station.Owner?.BrowseName}/{station.BrowseName}");
    }

    // online: for every RA station pull all PLC data types (UDT) without keeping tags.
    // One unused top-level tag per UDT is imported as a carrier and removed afterwards; nodes that existed before are never touched.
    [ExportMethod]
    public void ImportTypesForAllStations()
    {
        try
        {
            var stations = new List<Station>();
            void Walk(IUANode n)
            {
                foreach (var c in n.Children)
                {
                    if (c is Station s) stations.Add(s);
                    else if (c is IUAObject && !(c is Folder && c.BrowseName == "Tags")) Walk(c);
                }
            }
            Walk(Project.Current);
            Log.Info(LogCategory, $"Types import: {stations.Count} stations: {string.Join(", ", stations.Select(s => s.Owner?.BrowseName + "/" + s.BrowseName))}");
            foreach (var s in stations)
            {
                EnsureTagImporter(s);
                EnsureTagsRetentive(s);
            }
            _ = ImportTypesSequentially(stations);
        }
        catch (Exception ex)
        {
            Log.Error(LogCategory, "ImportTypesForAllStations failed: " + ex);
        }
    }

    private const string RetentivityStorageName = "PlcTagsRetentivityStorage";
    private const string RetentivityStorageFolder = "PlcManager";

    // adds the station Tags folder to PlcManager/PlcTagsRetentivityStorage (created if missing)
    private static void EnsureTagsRetentive(Station station)
    {
        var tags = station.Get("Tags");
        if (tags == null)
            return;
        var folder = Project.Current.Get(RetentivityStorageFolder);
        if (folder == null)
        {
            Log.Error(LogCategory, $"Folder '{RetentivityStorageFolder}' not found");
            return;
        }
        var storage = folder.Get<FTOptix.Retentivity.RetentivityStorage>(RetentivityStorageName);
        if (storage == null)
        {
            storage = InformationModel.MakeObject<FTOptix.Retentivity.RetentivityStorage>(RetentivityStorageName);
            folder.Add(storage);
            Log.Info(LogCategory, $"Retentivity storage {RetentivityStorageFolder}/{RetentivityStorageName} created");
        }
        var nodes = storage.Get("Nodes");
        if (nodes == null)
        {
            nodes = InformationModel.MakeObject("Nodes");
            storage.Add(nodes);
        }
        if (nodes.Children.OfType<IUAVariable>().Any(p => p.Value?.Value is NodeId id && id == tags.NodeId))
            return;
        int i = 1;
        while (nodes.Get("Node" + i) != null) i++;
        var ptr = InformationModel.MakeVariable<NodePointer>("Node" + i, OpcUa.DataTypes.NodeId);
        ptr.Value = tags.NodeId;
        nodes.Add(ptr);
        Log.Info(LogCategory, $"{station.Owner?.BrowseName}/{station.BrowseName}/Tags added to {RetentivityStorageName}");
    }

    private static readonly HashSet<string> BasicTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "BOOL", "BIT", "SINT", "INT", "DINT", "LINT", "USINT", "UINT", "UDINT", "ULINT", "REAL", "LREAL", "STRING", "BYTE", "WORD", "DWORD", "LWORD" };

    private const int ImportTimeoutSeconds = 60;

    private async Task ImportTypesSequentially(List<Station> stations)
    {
        foreach (var station in stations)
        {
            string name = $"{station.Owner?.BrowseName}/{station.BrowseName}";
            try
            {
                var tagsFolder = station.Get("Tags");
                var typesFolder = station.Get("DataTypes");
                var nodesBefore = new HashSet<NodeId>();
                void Snap(IUANode n) { if (n == null) return; foreach (var c in n.Children) { nodesBefore.Add(c.NodeId); Snap(c); } }
                Snap(tagsFolder);
                var symbolsBefore = new HashSet<string>();
                CollectSymbols(tagsFolder, symbolsBefore);
                var typesBefore = new HashSet<string>(typesFolder?.Children.SelectMany(c => new[] { c.BrowseName, c.DisplayName?.Text ?? c.BrowseName }) ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);

                var typesSeen = new HashSet<string>();
                var carriers = new List<string>();
                bool Filter(string symbol, string type)
                {
                    // tags already in the project are imported again with the same shape, so the importer keeps them
                    if (symbolsBefore.Contains(symbol) || symbolsBefore.Any(s => s.StartsWith(symbol + ".")))
                        return true;
                    if (carriers.Any(a => symbol.StartsWith(a + ".") || symbol.StartsWith(a + "[")))
                        return true;
                    string local = symbol.StartsWith("Program:") && symbol.IndexOf('.') > 0 ? symbol.Substring(symbol.IndexOf('.') + 1) : symbol;
                    if (local.Contains('.') || symbolsBefore.Contains(symbol))
                        return false;
                    string baseType = (type ?? "").Split('[')[0].Trim();
                    if (baseType.Length == 0 || BasicTypes.Contains(baseType) || typesBefore.Contains(baseType) || !typesSeen.Add(baseType))
                        return false;
                    carriers.Add(symbol);
                    return true;
                }

                var importer = station.TagImporter;
                importer.Mode = FetchMode.Online;
                importer.Source = ProjectSource.Studio5000LogixDesigner;
                int removed = 0;
                // TagStructure nodes have no SymbolName (only their members do), so carriers are removed
                // member by member and then every container created by this import that is left without tags
                bool IsCarrier(string sym) =>
                    !string.IsNullOrEmpty(sym) && !symbolsBefore.Contains(sym)
                    && carriers.Any(a => sym == a || sym.StartsWith(a + ".") || sym.StartsWith(a + "["));
                bool Clean(IUANode n)
                {
                    bool hasTags = false;
                    foreach (var c in n.Children.ToList())
                    {
                        if (c is FTOptix.CommunicationDriver.Tag && !(c is FTOptix.CommunicationDriver.TagStructure))
                        {
                            if (IsCarrier(c.GetVariable("SymbolName")?.Value)) { c.Delete(); removed++; }
                            else hasTags = true;
                        }
                        else if (c is Folder || c is FTOptix.CommunicationDriver.TagStructure)
                        {
                            bool keep = Clean(c);
                            if (!keep && (!nodesBefore.Contains(c.NodeId) || IsCarrier(c.GetVariable("SymbolName")?.Value))) { c.Delete(); removed++; }
                            else hasTags = true;
                        }
                    }
                    return hasTags;
                }
                string error = null;
                try
                {
                    var import = importer.Import(Filter);
                    if (await Task.WhenAny(import, Task.Delay(TimeSpan.FromSeconds(ImportTimeoutSeconds))) != import)
                        error = $"no response from PLC within {ImportTimeoutSeconds}s (route {station.Route})";
                    else
                        await import;
                }
                catch (Exception ex)
                {
                    error = ex.GetBaseException().Message;
                }
                finally
                {
                    // also after a failed or partial import: remove only the carrier tags (by SymbolName), never tags that existed before
                    try { var t = station.Get("Tags"); if (t != null) Clean(t); }
                    catch (Exception ex) { Log.Error(LogCategory, $"{name}: cleanup failed: {ex.GetBaseException().Message}"); }
                }
                if (error != null)
                {
                    Log.Error(LogCategory, $"{name}: types import failed - {error}. Station skipped, removed {removed} helper nodes");
                    continue;
                }
                var typesNow = station.Get("DataTypes")?.Children.Select(c => c.BrowseName).ToList() ?? new List<string>();
                var newTypes = typesNow.Where(t => !typesBefore.Contains(t)).ToList();
                Log.Info(LogCategory, $"{name}: carriers {carriers.Count}, removed {removed} helper nodes, data types {typesNow.Count} (new {newTypes.Count}: {string.Join(", ", newTypes)})");
            }
            catch (Exception ex)
            {
                Log.Error(LogCategory, $"{name}: types import failed: {ex.GetBaseException().Message}");
            }
        }
        Log.Info(LogCategory, "ImportTypesForAllStations finished - save the project (Ctrl+S)");
    }

    private static void CollectSymbols(IUANode node, HashSet<string> result)
    {
        if (node == null)
            return;
        foreach (var child in node.Children)
        {
            if (child is FTOptix.CommunicationDriver.Tag || child is FTOptix.CommunicationDriver.TagStructure)
            {
                string sym = child.GetVariable("SymbolName")?.Value;
                if (!string.IsNullOrEmpty(sym))
                    result.Add(sym);
            }
            if (child is Folder || child is FTOptix.CommunicationDriver.TagStructure)
                CollectSymbols(child, result);
        }
    }

    private const string TagImporterTypeName = "RAEtherNetIPTagImporter";
    private static NodeId tagImporterType;

    // ObjectType RAEtherNetIPTagImporter (urn:FTOptix:RAEtherNetIPTagImporter, i=3) - equivalent of TagImporterNodeIdMapper.RAEthernetIPTagImporterNodeId
    // verified by BrowseName; if the id changes in another version, the type is searched by name in the ObjectTypes tree
    private static NodeId ResolveTagImporterType()
    {
        if (tagImporterType != null)
            return tagImporterType;
        int ns = Project.Current.Context.GetNamespaceIndex("urn:FTOptix:RAEtherNetIPTagImporter");
        if (ns >= 0)
        {
            var known = new NodeId(ns, 3u);
            if (InformationModel.Get(known)?.BrowseName == TagImporterTypeName)
                return tagImporterType = known;
        }
        var stack = new Stack<IUANode>();
        stack.Push(InformationModel.Get(UAManagedCore.OpcUa.ObjectTypes.BaseObjectType));
        while (stack.Count > 0)
        {
            var t = stack.Pop();
            if (t.BrowseName == TagImporterTypeName)
            {
                Log.Warning(LogCategory, $"{TagImporterTypeName} found by name: {t.NodeId}");
                return tagImporterType = t.NodeId;
            }
            foreach (var sub in t.Refs.GetObjectTypes(UAManagedCore.OpcUa.ReferenceTypes.HasSubtype, false))
                stack.Push(sub);
        }
        throw new InvalidOperationException($"ObjectType {TagImporterTypeName} not found");
    }
}
