using System.Text;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime.InteropTypes;
using SI.Bindable;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UIElements;

namespace FmScreenPlayers;

[BepInPlugin(Guid, Name, Version)]
public sealed class Plugin : BasePlugin
{
    public const string Guid = "local.fmlive.screenplayers";
    public const string Name = "FM Screen Players";
    public const string Version = "1.6.0";

    internal static ManualLogSource PluginLog { get; private set; } = null!;

    public override void Load()
    {
        PluginLog = Log;
        AddComponent<ScreenPlayerReader>();
        Log.LogInfo($"{Name} {Version} loaded. PowerShell bridge ready; Ctrl+Shift+N also exports manually.");
    }
}

public sealed class ScreenPlayerReader : MonoBehaviour
{
    private int _cooldownFrames;
    private int _bridgePollFrames;

    public ScreenPlayerReader(IntPtr pointer) : base(pointer)
    {
    }

    private void Update()
    {
        if (_cooldownFrames > 0)
        {
            _cooldownFrames--;
        }

        if (--_bridgePollFrames <= 0)
        {
            _bridgePollFrames = 15;
            ProcessBridgeRequest();
            ProcessViewRequest();
        }

        Keyboard keyboard = Keyboard.current;
        if (keyboard is null || _cooldownFrames > 0)
        {
            return;
        }

        bool control = keyboard.leftCtrlKey.isPressed || keyboard.rightCtrlKey.isPressed;
        bool shift = keyboard.leftShiftKey.isPressed || keyboard.rightShiftKey.isPressed;
        if (control && shift && keyboard.nKey.wasPressedThisFrame)
        {
            _cooldownFrames = 30;
            string directory = GetGameDocumentsDirectory();
            string outputPath = Path.Combine(directory, $"screen_players_{DateTime.Now:yyyyMMdd_HHmmss}.json");
            ExportCurrentScreen(outputPath, Guid.NewGuid().ToString("N"), "auto");
        }
    }

    private static void ProcessBridgeRequest()
    {
        string requestPath = Path.Combine(GetBridgeDirectory(), "export.request");
        if (!File.Exists(requestPath))
        {
            return;
        }

        string requestId = "unknown";
        string outputPath = null;
        try
        {
            string[] lines = File.ReadAllLines(requestPath);
            File.Delete(requestPath);
            if (lines.Length < 2 || string.IsNullOrWhiteSpace(lines[0]) || string.IsNullOrWhiteSpace(lines[1]))
            {
                throw new InvalidDataException("The export request is incomplete.");
            }

            requestId = lines[0].Trim();
            outputPath = Path.GetFullPath(lines[1].Trim());
            string tableSelector = lines.Length >= 3 ? lines[2].Trim() : "auto";
            ExportCurrentScreen(outputPath, requestId, tableSelector);
        }
        catch (Exception exception)
        {
            Plugin.PluginLog.LogError($"Bridge request failed: {exception}");
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                WriteJson(outputPath, BuildErrorJson(requestId, exception.Message));
            }
        }
    }

    private static void ProcessViewRequest()
    {
        string requestPath = Path.Combine(GetBridgeDirectory(), "view.request");
        if (!File.Exists(requestPath))
        {
            return;
        }

        string requestId = "unknown";
        string outputPath = null;
        try
        {
            string[] lines = File.ReadAllLines(requestPath);
            File.Delete(requestPath);
            if (lines.Length < 4)
            {
                throw new InvalidDataException("The view request must contain a name and at least one column.");
            }

            requestId = lines[0].Trim();
            outputPath = Path.GetFullPath(lines[1].Trim());
            string viewName = lines[2].Trim();
            string[] columns = lines.Skip(3).Where(value => !string.IsNullOrWhiteSpace(value)).ToArray();
            CreateShortlistView(outputPath, requestId, viewName, columns);
        }
        catch (Exception exception)
        {
            Plugin.PluginLog.LogError($"View-generator request failed: {exception}");
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                WriteJson(outputPath, BuildErrorJson(requestId, exception.Message));
            }
        }
    }

    private static void CreateShortlistView(
        string outputPath,
        string requestId,
        string viewName,
        IReadOnlyList<string> requestedColumns)
    {
        StreamedTable table = FindShortlistStreamedTable();
        StreamedTableViewSettingsCollection settings = table.m_streamedTableViewSettingsCollection;
        if (settings is null)
        {
            throw new InvalidOperationException("The shortlist table has no view-settings collection.");
        }

        Dictionary<string, List<AvailableColumn>> available = ReadAvailableColumns(table, settings);
        var resolved = new List<AvailableColumn>();
        var missing = new List<string>();
        foreach (string requested in requestedColumns)
        {
            string key = NormalizeColumnName(requested);
            if (!available.TryGetValue(key, out List<AvailableColumn> matches) || matches.Count == 0)
            {
                missing.Add(requested);
                continue;
            }

            AvailableColumn match = matches[0];
            if (!resolved.Any(column => column.Id.Equals(match.Id, StringComparison.OrdinalIgnoreCase)))
            {
                resolved.Add(match);
            }
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Columns not available on this shortlist table: " + string.Join(", ", missing));
        }

        var config = new Il2CppSystem.Collections.Generic.List<StreamedTableView.ColumnConfiguration>();
        StreamedTableView currentView = table.m_streamedTableView;
        if (currentView is not null && currentView.TableConfig is not null)
        {
            for (int index = 0; index < currentView.TableConfig.Count; index++)
            {
                StreamedTableView.ColumnConfiguration existing = currentView.TableConfig[index];
                if (existing.ColumnMetadata is not null && existing.ColumnMetadata.Required)
                {
                    config.Add(new StreamedTableView.ColumnConfiguration(
                        existing.ColumnID,
                        new StreamedTableView.ColumnMetadata(existing.ColumnMetadata),
                        false));
                }
            }
        }

        foreach (AvailableColumn column in resolved)
        {
            config.Add(new StreamedTableView.ColumnConfiguration(column.Id, false));
        }

        string serialisedName = settings.GenerateUniqueCustomViewName(viewName);
        StreamedTableView customView = settings.CreateCustomViewFromTableConfig(serialisedName, config);
        settings.RenameCustomView(customView, viewName);
        settings.SaveCustomView(customView);
        table.UpdateStreamedTableView(customView, true);
        table.UpdateCustomViewDropdown();

        string exportData = settings.CreateExportDataFromCustomView(customView);
        WriteJson(outputPath, BuildViewSuccessJson(requestId, viewName, serialisedName, resolved, exportData));
        Plugin.PluginLog.LogInfo(
            $"Created shortlist view '{viewName}' with {resolved.Count} requested column(s).");
    }

    private static void ExportCurrentScreen(string outputPath, string requestId, string tableSelector)
    {
        try
        {
            TableExport table = ReadCurrentPlayerTable(tableSelector);
            if (table.Rows.Count == 0)
            {
                string message = "No player names found. Open a screen containing the standard FM26 player table.";
                Plugin.PluginLog.LogWarning(message);
                WriteJson(outputPath, BuildErrorJson(requestId, message));
                return;
            }

            WriteJson(outputPath, BuildSuccessJson(requestId, table));

            Plugin.PluginLog.LogInfo(
                $"Exported {table.Rows.Count} row(s) and {table.Columns.Count} column(s) from the current table.");
            foreach (List<string> row in table.Rows)
            {
                Plugin.PluginLog.LogInfo($"  {row[table.PlayerColumnOffset]}");
            }
            Plugin.PluginLog.LogInfo($"Written to {outputPath}");
        }
        catch (Exception exception)
        {
            Plugin.PluginLog.LogError($"Screen-player export failed: {exception}");
            WriteJson(outputPath, BuildErrorJson(requestId, exception.Message));
        }
    }

    private static string GetGameDocumentsDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "Sports Interactive",
        "Football Manager 2026");

    private static string GetBridgeDirectory() => Path.Combine(GetGameDocumentsDirectory(), "FmLiveBridge");

    private static string BuildSuccessJson(string requestId, TableExport table)
    {
        var json = new StringBuilder();
        json.AppendLine("{");
        json.Append("  \"requestId\": \"").Append(JsonEscape(requestId)).AppendLine("\",");
        json.Append("  \"generatedAtUtc\": \"").Append(DateTime.UtcNow.ToString("O")).AppendLine("\",");
        json.Append("  \"count\": ").Append(table.Rows.Count).AppendLine(",");
        json.AppendLine("  \"columns\": [");
        for (int index = 0; index < table.Columns.Count; index++)
        {
            TableColumn column = table.Columns[index];
            json.AppendLine("    {");
            json.Append("      \"index\": ").Append(column.Index).AppendLine(",");
            AppendJsonProperty(json, "key", column.Key, true);
            AppendJsonProperty(json, "header", column.Header, false);
            json.Append("    }");
            json.AppendLine(index == table.Columns.Count - 1 ? string.Empty : ",");
        }
        json.AppendLine("  ],");
        json.AppendLine("  \"players\": [");
        for (int rowIndex = 0; rowIndex < table.Rows.Count; rowIndex++)
        {
            List<string> row = table.Rows[rowIndex];
            json.AppendLine("    {");
            for (int columnOffset = 0; columnOffset < table.Columns.Count; columnOffset++)
            {
                AppendJsonProperty(
                    json,
                    table.Columns[columnOffset].Key,
                    row[columnOffset],
                    columnOffset < table.Columns.Count - 1);
            }
            json.Append("    }");
            json.AppendLine(rowIndex == table.Rows.Count - 1 ? string.Empty : ",");
        }
        json.AppendLine("  ]");
        json.AppendLine("}");
        return json.ToString();
    }

    private static void AppendJsonProperty(StringBuilder json, string name, string value, bool trailingComma)
    {
        json.Append("      \"").Append(name).Append("\": \"")
            .Append(JsonEscape(value)).Append('"');
        json.AppendLine(trailingComma ? "," : string.Empty);
    }

    private static string BuildErrorJson(string requestId, string message) =>
        "{\n" +
        $"  \"requestId\": \"{JsonEscape(requestId)}\",\n" +
        $"  \"error\": \"{JsonEscape(message)}\"\n" +
        "}\n";

    private static string BuildViewSuccessJson(
        string requestId,
        string viewName,
        string serialisedName,
        IReadOnlyList<AvailableColumn> columns,
        string exportData)
    {
        var json = new StringBuilder();
        json.AppendLine("{");
        json.Append("  \"requestId\": \"").Append(JsonEscape(requestId)).AppendLine("\",");
        json.Append("  \"viewName\": \"").Append(JsonEscape(viewName)).AppendLine("\",");
        json.Append("  \"serialisedName\": \"").Append(JsonEscape(serialisedName)).AppendLine("\",");
        json.AppendLine("  \"columns\": [");
        for (int index = 0; index < columns.Count; index++)
        {
            AvailableColumn column = columns[index];
            json.Append("    { \"name\": \"").Append(JsonEscape(column.Name))
                .Append("\", \"id\": \"").Append(JsonEscape(column.Id)).Append("\" }")
                .AppendLine(index == columns.Count - 1 ? string.Empty : ",");
        }
        json.AppendLine("  ],");
        json.Append("  \"exportData\": \"").Append(JsonEscape(exportData ?? string.Empty)).AppendLine("\"");
        json.AppendLine("}");
        return json.ToString();
    }

    private static void WriteJson(string outputPath, string json)
    {
        string directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string temporaryPath = outputPath + ".tmp";
        File.WriteAllText(temporaryPath, json, new UTF8Encoding(false));
        File.Move(temporaryPath, outputPath, true);
    }

    private static StreamedTable FindShortlistStreamedTable()
    {
        foreach (UIDocument document in UnityEngine.Object.FindObjectsOfType<UIDocument>())
        {
            VisualElement root = document.rootVisualElement;
            if (root is null)
            {
                continue;
            }

            foreach (TableCandidate candidate in FindTableCandidates(root))
            {
                if (candidate.Container.name.IndexOf("shortlist", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                try
                {
                    StreamedTable table = ((Il2CppObjectBase)candidate.Container).TryCast<StreamedTable>();
                    if (table is not null)
                    {
                        return table;
                    }
                }
                catch
                {
                }
            }
        }

        throw new InvalidOperationException(
            "No live shortlist StreamedTable found. Open Recruitment > Shortlist before creating the view.");
    }

    private static Dictionary<string, List<AvailableColumn>> ReadAvailableColumns(
        StreamedTable table,
        StreamedTableViewSettingsCollection settings)
    {
        var available = new Dictionary<string, List<AvailableColumn>>(StringComparer.OrdinalIgnoreCase);

        settings.BuildContextMenuData();
        if (settings.m_builtContextMenuData is not null)
        {
            for (int index = 0; index < settings.m_builtContextMenuData.Count; index++)
            {
                CollectAvailableColumns(settings.m_builtContextMenuData[index], available);
            }
        }

        // Also map the currently visible headers. This remains useful if a skin supplies no context-menu metadata.
        List<TableColumn> visibleColumns = FindTableColumns(table);
        if (table.m_columnIDs is not null)
        {
            int count = Math.Min(visibleColumns.Count, table.m_columnIDs.Count);
            for (int index = 0; index < count; index++)
            {
                AddAvailableColumn(available, visibleColumns[index].Header, table.m_columnIDs[index]);
            }
        }

        return available;
    }

    private static void CollectAvailableColumns(
        SIDropdownElement<string> element,
        Dictionary<string, List<AvailableColumn>> output)
    {
        if (element is null)
        {
            return;
        }

        string id = element.PropertyValue;
        string name = element.DisplayValue.TranslatedString;
        if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
        {
            AddAvailableColumn(output, name, id);
        }

        if (element.ChildList is null)
        {
            return;
        }

        for (int index = 0; index < element.ChildList.Count; index++)
        {
            CollectAvailableColumns(element.ChildList[index], output);
        }
    }

    private static void AddAvailableColumn(
        Dictionary<string, List<AvailableColumn>> output,
        string name,
        string id)
    {
        string key = NormalizeColumnName(name);
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        if (!output.TryGetValue(key, out List<AvailableColumn> matches))
        {
            matches = [];
            output[key] = matches;
        }

        if (!matches.Any(column => column.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
        {
            matches.Add(new AvailableColumn(name.Trim(), id));
        }
    }

    private static string NormalizeColumnName(string value) =>
        new string((value ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string JsonEscape(string value)
    {
        if (value is null)
        {
            return string.Empty;
        }

        var escaped = new StringBuilder(value.Length + 8);
        foreach (char character in value)
        {
            switch (character)
            {
                case '\\': escaped.Append("\\\\"); break;
                case '"': escaped.Append("\\\""); break;
                case '\r': escaped.Append("\\r"); break;
                case '\n': escaped.Append("\\n"); break;
                case '\t': escaped.Append("\\t"); break;
                default:
                    if (character < ' ')
                    {
                        escaped.Append("\\u").Append(((int)character).ToString("x4"));
                    }
                    else
                    {
                        escaped.Append(character);
                    }
                    break;
            }
        }
        return escaped.ToString();
    }

    private static TableExport ReadCurrentPlayerTable(string tableSelector)
    {
        var bestMatch = new TableExport([], [], -1);
        int bestScore = -1;

        foreach (UIDocument document in UnityEngine.Object.FindObjectsOfType<UIDocument>())
        {
            VisualElement root = document.rootVisualElement;
            if (root is null)
            {
                continue;
            }

            foreach (TableCandidate candidate in FindTableCandidates(root))
            {
                if (!MatchesTableSelector(candidate, tableSelector))
                {
                    continue;
                }

                List<TableColumn> columns = FindTableColumns(candidate.Container);
                int playerColumnOffset = FindPlayerColumn(columns);
                if (playerColumnOffset < 0)
                {
                    continue;
                }

                var rows = new List<List<string>>();
                Plugin.PluginLog.LogDebug(
                    $"Reading {candidate.View.childCount} realized row element(s) from '{candidate.Container.name}'.");
                for (int index = 0; index < candidate.View.childCount; index++)
                {
                    List<string> row = ReadTableRow(candidate.View.ElementAt(index), columns);
                    if (row.Count > playerColumnOffset && IsLikelyName(row[playerColumnOffset]))
                    {
                        rows.Add(row);
                    }
                }

                Plugin.PluginLog.LogDebug(
                    $"Player-table candidate '{candidate.Container.name}' has {rows.Count} realized row(s).");

                // FM can retain the previous squad table behind the shortlist. Prefer a visibly laid-out table,
                // then use realized row count to choose between candidates on the active screen.
                int score = rows.Count + (IsVisiblyLaidOut(candidate.View) ? 1_000_000 : 0);
                if (score > bestScore)
                {
                    bestMatch = new TableExport(columns, rows, playerColumnOffset);
                    bestScore = score;
                }
            }
        }

        return bestMatch;
    }

    private static bool MatchesTableSelector(TableCandidate candidate, string tableSelector)
    {
        if (string.IsNullOrWhiteSpace(tableSelector) ||
            tableSelector.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (tableSelector.Equals("shortlist", StringComparison.OrdinalIgnoreCase))
        {
            return !string.IsNullOrWhiteSpace(candidate.Container.name) &&
                   candidate.Container.name.IndexOf("shortlist", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        throw new ArgumentException($"Unsupported table selector '{tableSelector}'.");
    }

    private static bool IsVisiblyLaidOut(VisualElement element)
    {
        try
        {
            return element.visible &&
                   element.resolvedStyle.display != DisplayStyle.None &&
                   element.worldBound.width > 1 &&
                   element.worldBound.height > 1;
        }
        catch
        {
            return false;
        }
    }

    private static List<TableCandidate> FindTableCandidates(VisualElement root)
    {
        var candidates = new List<TableCandidate>();

        // Squad and player-search screens use this well-known name.
        var namedTables = new List<VisualElement>();
        CollectByName(root, "playertable", namedTables);
        foreach (VisualElement table in namedTables)
        {
            AddTableCandidate(candidates, table);
        }

        // Shortlist screens can wrap the same table in a differently named component. Locate it by
        // its header/View structure so the exporter does not depend on a skin-specific container name.
        var headerRows = new List<VisualElement>();
        CollectByName(root, "column-headers", headerRows);
        foreach (VisualElement headers in headerRows)
        {
            VisualElement container = headers.parent;
            for (int depth = 0; container is not null && depth < 8; depth++, container = container.parent)
            {
                if (FindByName(container, "View") is not null)
                {
                    AddTableCandidate(candidates, container);
                    break;
                }
            }
        }

        return candidates;
    }

    private static void AddTableCandidate(List<TableCandidate> candidates, VisualElement container)
    {
        VisualElement view = FindByName(container, "View");
        VisualElement headers = FindByName(container, "column-headers");
        if (view is null || headers is null ||
            candidates.Any(candidate => ReferenceEquals(candidate.View, view)))
        {
            return;
        }

        candidates.Add(new TableCandidate(container, view));
    }

    private static int FindPlayerColumn(List<TableColumn> columns)
    {
        string[] exactHeaders = ["Player", "Player Name", "Name"];
        foreach (string expected in exactHeaders)
        {
            int offset = columns.FindIndex(column =>
                NormalizeHeader(column.Header).Equals(expected, StringComparison.OrdinalIgnoreCase));
            if (offset >= 0)
            {
                return offset;
            }
        }

        int playerHeader = columns.FindIndex(column =>
            NormalizeHeader(column.Header).StartsWith("Player ", StringComparison.OrdinalIgnoreCase));
        if (playerHeader >= 0)
        {
            return playerHeader;
        }

        Plugin.PluginLog.LogWarning(
            "Could not resolve a Player/Name header; using FM26's default player column index 3.");
        return columns.FindIndex(column => column.Index == 3);
    }

    private static string NormalizeHeader(string header) => header.Trim().TrimEnd('.', ':').Trim();

    private static List<TableColumn> FindTableColumns(VisualElement playerTable)
    {
        var columns = new List<TableColumn>();
        VisualElement headers = FindByName(playerTable, "column-headers");
        if (headers is null)
        {
            return columns;
        }

        var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < headers.childCount; index++)
        {
            var texts = new List<string>();
            CollectTexts(headers.ElementAt(index), texts, 0);
            string label = texts
                .Where(text => !string.IsNullOrWhiteSpace(text))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(text => text.Length)
                .FirstOrDefault() ?? string.Empty;
            Plugin.PluginLog.LogDebug($"Table header {index}: {label}");

            string baseKey = string.IsNullOrWhiteSpace(label) ? $"column_{index}" : label.Trim();
            string key = baseKey;
            int suffix = 2;
            while (!usedKeys.Add(key))
            {
                key = $"{baseKey}_{suffix++}";
            }
            columns.Add(new TableColumn(index, label, key));
        }

        Plugin.PluginLog.LogInfo($"Discovered {columns.Count} table column(s): " +
                                 string.Join(" | ", columns.Select(column => column.Key)));
        return columns;
    }

    private static List<string> ReadTableRow(VisualElement row, List<TableColumn> columns)
    {
        if (row.childCount == 0)
        {
            return [];
        }

        // FM26 rows wrap their cells in a selection container. Cell 1 is the player column.
        VisualElement cells = row.ElementAt(0);
        if (cells.childCount == 1 && cells.ElementAt(0).childCount > 1)
        {
            cells = cells.ElementAt(0);
        }
        var values = new List<string>(columns.Count);
        foreach (TableColumn column in columns)
        {
            values.Add(ReadCellValue(cells, column.Index));
        }
        return values;
    }

    private static string ReadCellValue(VisualElement cells, int columnIndex)
    {
        if (columnIndex < 0 || cells.childCount <= columnIndex)
        {
            return string.Empty;
        }

        var texts = new List<string>();
        CollectTexts(cells.ElementAt(columnIndex), texts, 0);

        return texts
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(text => text.Length)
            .FirstOrDefault() ?? string.Empty;
    }

    private sealed class TableColumn
    {
        public TableColumn(int index, string header, string key)
        {
            Index = index;
            Header = header;
            Key = key;
        }

        public int Index { get; }
        public string Header { get; }
        public string Key { get; }
    }

    private sealed class TableExport
    {
        public TableExport(List<TableColumn> columns, List<List<string>> rows, int playerColumnOffset)
        {
            Columns = columns;
            Rows = rows;
            PlayerColumnOffset = playerColumnOffset;
        }

        public List<TableColumn> Columns { get; }
        public List<List<string>> Rows { get; }
        public int PlayerColumnOffset { get; }
    }

    private sealed class TableCandidate
    {
        public TableCandidate(VisualElement container, VisualElement view)
        {
            Container = container;
            View = view;
        }

        public VisualElement Container { get; }
        public VisualElement View { get; }
    }

    private sealed class AvailableColumn
    {
        public AvailableColumn(string name, string id)
        {
            Name = name;
            Id = id;
        }

        public string Name { get; }
        public string Id { get; }
    }

    private static void CollectTexts(VisualElement element, List<string> output, int depth)
    {
        if (depth > 20)
        {
            return;
        }

        string text = GetText(element);
        if (!string.IsNullOrWhiteSpace(text))
        {
            output.Add(StripMarkup(text));
        }

        for (int index = 0; index < element.childCount; index++)
        {
            CollectTexts(element.ElementAt(index), output, depth + 1);
        }
    }

    private static string GetText(VisualElement element)
    {
        try
        {
            TextElement textElement = ((Il2CppObjectBase)element).TryCast<TextElement>();
            if (textElement is not null && !string.IsNullOrWhiteSpace(textElement.text))
            {
                return textElement.text.Trim();
            }
        }
        catch
        {
            // Some native UI elements cannot be cast to TextElement.
        }

        try
        {
            return string.IsNullOrWhiteSpace(element.tooltip) ? null : element.tooltip.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsLikelyName(string value)
    {
        if (value.Length < 3 || value.Length > 100)
        {
            return false;
        }

        return value.Any(char.IsLetter) &&
               !value.Equals("Player", StringComparison.OrdinalIgnoreCase) &&
               !value.Equals("Unknown", StringComparison.OrdinalIgnoreCase);
    }

    private static string StripMarkup(string value)
    {
        var result = new StringBuilder(value.Length);
        bool insideTag = false;
        foreach (char character in value)
        {
            if (character == '<')
            {
                insideTag = true;
            }
            else if (character == '>')
            {
                insideTag = false;
            }
            else if (!insideTag)
            {
                result.Append(character);
            }
        }
        return result.ToString().Trim();
    }

    private static VisualElement FindByName(VisualElement element, string name)
    {
        if (element.name == name)
        {
            return element;
        }

        for (int index = 0; index < element.childCount; index++)
        {
            VisualElement found = FindByName(element.ElementAt(index), name);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static void CollectByName(VisualElement element, string name, List<VisualElement> output)
    {
        if (element.name == name)
        {
            output.Add(element);
        }

        for (int index = 0; index < element.childCount; index++)
        {
            CollectByName(element.ElementAt(index), name, output);
        }
    }
}
