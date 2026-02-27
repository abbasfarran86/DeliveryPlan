using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

// ---------------------------
// Config (env vars preferred)
// ---------------------------
//nextgreenx/NextGreen
while (true)
{
    var exitCode = await RunAsync();

    if (exitCode == 0 || exitCode == 130)
    {
        Environment.Exit(exitCode);
        return;
    }

    if (!AskRetry())
    {
        Environment.Exit(exitCode);
        return;
    }

    Console.WriteLine("Retrying...");
}

// ---------------------------
// Helpers / Models
// ---------------------------

static async Task<int> RunAsync()
{
    try
    {
        string org = "nextgreenx";                // e.g. "myorg"
        string project = "NextGreen";             // e.g. "MyProject"
        string pat = RequireEnv("ADO_PAT");       // PAT from environment
        var iterationNumber = ReadIterationNumber();
        string iterationPath = $"{project}\\Sprint {iterationNumber}"; // e.g. "MyProject\\Sprint 12"
        string outPdf = Env("OUT_PDF") ?? $"ADO-Report-{DateTime.UtcNow:yyyyMMdd-HHmm}.pdf";
        const string BuildMarker = "DeliveryPlan renderer=questpdf hierarchy=parent-child";

        var http = CreateAdoHttpClient(org, pat);

        Console.WriteLine("Resolving iteration dates...");
        var (fromDate, toDate) = await GetIterationDateRange(http, project, iterationPath);
        Console.WriteLine($"Iteration date range: {fromDate:yyyy-MM-dd} - {toDate:yyyy-MM-dd}");

        Console.WriteLine(BuildMarker);
        Console.WriteLine("Querying work items...");
        var ids = await QueryWorkItemIdsByWiql(http, org, project, iterationPath, fromDate, toDate);

        if (ids.Count == 0)
        {
            Console.WriteLine("No work items found for the given filters.");
            return 0;
        }

        Console.WriteLine($"Found {ids.Count} work items. Fetching details...");
        var items = await GetWorkItems(http, org, project, ids);

        var report = new ReportModel
        {
            Org = org,
            Project = project,
            IterationPath = iterationPath,
            From = fromDate,
            To = toDate,
            GeneratedUtc = DateTime.UtcNow,
            Items = items
        };

        Console.WriteLine("Generating PDF...");
        GeneratePdfReport(report, outPdf);

        Console.WriteLine($"Done: {outPdf}");
        return 0;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("Operation canceled.");
        return 130;
    }
    catch (HttpRequestException ex)
    {
        Console.Error.WriteLine($"Network error: {ex.Message}");
        return 2;
    }
    catch (InvalidOperationException ex)
    {
        Console.Error.WriteLine($"Error: {ex.Message}");
        return 1;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Unexpected error: {ex.Message}");
        return 1;
    }
}

static bool AskRetry()
{
    while (true)
    {
        Console.Write("Retry? (y/N): ");
        var input = Console.ReadLine();

        if (string.IsNullOrWhiteSpace(input))
            return false;

        var answer = input.Trim();
        if (answer.Equals("y", StringComparison.OrdinalIgnoreCase) ||
            answer.Equals("yes", StringComparison.OrdinalIgnoreCase))
            return true;

        if (answer.Equals("n", StringComparison.OrdinalIgnoreCase) ||
            answer.Equals("no", StringComparison.OrdinalIgnoreCase))
            return false;

        Console.WriteLine("Please answer y or n.");
    }
}

static HttpClient CreateAdoHttpClient(string org, string pat)
{
    var http = new HttpClient
    {
        BaseAddress = new Uri($"https://dev.azure.com/{org}/")
    };

    // Basic auth: username can be blank, password is PAT
    var token = Convert.ToBase64String(Encoding.ASCII.GetBytes($":{pat}"));
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", token);
    http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    return http;
}

static int ReadIterationNumber()
{
    while (true)
    {
        Console.Write("Enter iteration number: ");
        var input = Console.ReadLine();

        if (input is null)
            throw new InvalidOperationException("No input received for iteration number.");

        if (int.TryParse(input.Trim(), out var value) && value > 0)
            return value;

        Console.WriteLine("Invalid input. Enter a positive whole number (example: 55).");
    }
}

static async Task<(DateTime From, DateTime To)> GetIterationDateRange(
    HttpClient http,
    string project,
    string iterationPath)
{
    var normalizedPath = NormalizeIterationPath(project, iterationPath);
    var pathSegments = normalizedPath
        .Replace('/', '\\')
        .Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    if (pathSegments.Length == 0)
        throw new InvalidOperationException($"IterationPath '{iterationPath}' does not identify a concrete iteration node.");

    var encodedPath = string.Join("/", pathSegments.Select(Uri.EscapeDataString));
    var url = $"{project}/_apis/wit/classificationnodes/iterations/{encodedPath}?api-version=7.1";
    var resp = await http.GetAsync(url);
    await EnsureSuccess(resp);

    var json = await resp.Content.ReadAsStringAsync();
    var node = JsonSerializer.Deserialize<ClassificationNodeResponse>(json, JsonOptions())
        ?? throw new InvalidOperationException($"Could not parse iteration metadata for '{iterationPath}'.");

    if (!node.Attributes.StartDate.HasValue || !node.Attributes.FinishDate.HasValue)
        throw new InvalidOperationException(
            $"Iteration '{node.Path}' is missing startDate/finishDate. Set both dates in Azure DevOps iteration settings.");

    var from = node.Attributes.StartDate.Value.Date;
    var to = node.Attributes.FinishDate.Value.Date;
    return (from, to);
}

static string NormalizeIterationPath(string project, string iterationPath)
{
    if (string.IsNullOrWhiteSpace(iterationPath))
        throw new InvalidOperationException("IterationPath cannot be empty.");

    var normalized = iterationPath.Trim().Replace('/', '\\');
    var projectPrefix = $"{project}\\";

    if (normalized.StartsWith(projectPrefix, StringComparison.OrdinalIgnoreCase))
        return normalized[projectPrefix.Length..];

    return normalized;
}

static async Task<List<int>> QueryWorkItemIdsByWiql(
    HttpClient http,
    string org,
    string project,
    string iterationPath,
    DateTime fromDate,
    DateTime toDate)
{
    // Azure DevOps WIQL expects dates as ISO strings.
    // We filter by ChangedDate to capture work items updated in the interval.
    var fromDateLiteral = fromDate.Date.ToString("yyyy-MM-dd");
    var toExclusiveDateLiteral = toDate.Date.AddDays(1).ToString("yyyy-MM-dd");

    var wiql = new
    {
        query = $@"
SELECT [System.Id]
FROM WorkItems
WHERE
  [System.TeamProject] = '{EscapeWiql(project)}'
  AND [System.IterationPath] UNDER '{EscapeWiql(iterationPath)}'
  AND [System.ChangedDate] >= '{fromDateLiteral}'
  AND [System.ChangedDate] < '{toExclusiveDateLiteral}'
ORDER BY [System.ChangedDate] DESC"
    };

    var content = new StringContent(JsonSerializer.Serialize(wiql), Encoding.UTF8, "application/json");
    var resp = await http.PostAsync($"{project}/_apis/wit/wiql?api-version=7.1", content);
    await EnsureSuccess(resp);

    var json = await resp.Content.ReadAsStringAsync();
    var wiqlResp = JsonSerializer.Deserialize<WiqlResponse>(json, JsonOptions())!;

    return wiqlResp.WorkItems.Select(w => w.Id).ToList();
}

static async Task<List<WorkItemRow>> GetWorkItems(
    HttpClient http,
    string org,
    string project,
    List<int> ids)
{
    var byId = new Dictionary<int, WorkItemRow>();

    await FetchWorkItemsInto(http, project, ids, byId, isInScope: true);

    // Bring in missing parent items so hierarchy can be rendered cleanly.
    while (true)
    {
        var missingParentIds = byId.Values
            .Where(x => x.ParentId.HasValue && !byId.ContainsKey(x.ParentId.Value))
            .Select(x => x.ParentId!.Value)
            .Distinct()
            .ToList();

        if (missingParentIds.Count == 0)
            break;

        var beforeCount = byId.Count;
        await FetchWorkItemsInto(http, project, missingParentIds, byId, isInScope: false);

        if (byId.Count == beforeCount)
            break;
    }

    return byId.Values.ToList();
}

static DateTime? TryParseAdoDate(string? s)
{
    if (string.IsNullOrWhiteSpace(s)) return null;
    if (DateTime.TryParse(s, out var dt)) return dt;
    return null;
}

static string? GetIdentityDisplayName(Dictionary<string, JsonElement> fields, string fieldName)
{
    if (!fields.TryGetValue(fieldName, out var el)) return null;

    // Sometimes identity fields come as object with displayName
    if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("displayName", out var dn))
        return dn.GetString();

    // Sometimes it may just be a string
    if (el.ValueKind == JsonValueKind.String)
        return el.GetString();

    return null;
}

static T? GetField<T>(Dictionary<string, JsonElement> fields, string fieldName)
{
    if (!fields.TryGetValue(fieldName, out var el)) return default;

    try
    {
        if (typeof(T) == typeof(string))
        {
            if (el.ValueKind == JsonValueKind.String) return (T?)(object?)el.GetString();
            return (T?)(object?)el.ToString();
        }

        return JsonSerializer.Deserialize<T>(el.GetRawText(), JsonOptions());
    }
    catch
    {
        return default;
    }
}

static async Task FetchWorkItemsInto(
    HttpClient http,
    string project,
    List<int> ids,
    Dictionary<int, WorkItemRow> byId,
    bool isInScope)
{
    if (ids.Count == 0)
        return;

    // ADO has practical URL limits; batch in chunks.
    const int chunkSize = 180;

    for (int i = 0; i < ids.Count; i += chunkSize)
    {
        var batch = ids.Skip(i).Take(chunkSize).Distinct().ToArray();
        var idsCsv = string.Join(",", batch);
        if (string.IsNullOrWhiteSpace(idsCsv))
            continue;

        var url = $"{project}/_apis/wit/workitems?ids={idsCsv}&$expand=Relations&api-version=7.1";
        var resp = await http.GetAsync(url);
        await EnsureSuccess(resp);

        var json = await resp.Content.ReadAsStringAsync();
        var wiResp = JsonSerializer.Deserialize<WorkItemsResponse>(json, JsonOptions())!;

        foreach (var wi in wiResp.Value)
        {
            string title = GetField<string>(wi.Fields, "System.Title") ?? "";
            string type = GetField<string>(wi.Fields, "System.WorkItemType") ?? "";
            string state = GetField<string>(wi.Fields, "System.State") ?? "";
            string changed = GetField<string>(wi.Fields, "System.ChangedDate") ?? "";
            string assignedTo = GetIdentityDisplayName(wi.Fields, "System.AssignedTo") ?? "";
            string start = GetField<string>(wi.Fields, "Microsoft.VSTS.Scheduling.StartDate") ?? "";
            string target = GetField<string>(wi.Fields, "Microsoft.VSTS.Scheduling.TargetDate") ?? "";
            string finish = GetField<string>(wi.Fields, "Microsoft.VSTS.Scheduling.FinishDate") ?? "";
            var startDate = TryParseAdoDate(start)?.Date;
            var endDate = (TryParseAdoDate(target) ?? TryParseAdoDate(finish))?.Date;

            var row = new WorkItemRow
            {
                Id = wi.Id,
                Title = title,
                Type = type,
                State = state,
                ChangedDate = TryParseAdoDate(changed),
                StartDate = startDate,
                EndDate = endDate,
                AssignedTo = assignedTo,
                Url = wi.Url,
                ParentId = ExtractParentId(wi.Relations),
                IsInScope = isInScope
            };

            if (byId.TryGetValue(row.Id, out var existing))
                row.IsInScope = row.IsInScope || existing.IsInScope;

            byId[row.Id] = row;
        }
    }
}

static int? ExtractParentId(List<WorkItemRelationDto> relations)
{
    var parentLink = relations.FirstOrDefault(x =>
        string.Equals(x.Rel, "System.LinkTypes.Hierarchy-Reverse", StringComparison.OrdinalIgnoreCase));

    if (parentLink is null)
        return null;

    return TryParseWorkItemIdFromUrl(parentLink.Url);
}

static int? TryParseWorkItemIdFromUrl(string? url)
{
    if (string.IsNullOrWhiteSpace(url))
        return null;

    var slash = url.LastIndexOf('/');
    if (slash < 0 || slash >= url.Length - 1)
        return null;

    var tail = url[(slash + 1)..];
    var queryIndex = tail.IndexOf('?');
    if (queryIndex >= 0)
        tail = tail[..queryIndex];

    return int.TryParse(tail, out var id) ? id : null;
}

static List<HierarchyRow> BuildHierarchyRows(List<WorkItemRow> items)
{
    var byId = items
        .GroupBy(x => x.Id)
        .ToDictionary(g => g.Key, g => g.First());

    static IOrderedEnumerable<WorkItemRow> SortRows(IEnumerable<WorkItemRow> rows)
    {
        return rows
            .OrderByDescending(x => x.ChangedDate ?? DateTime.MinValue)
            .ThenBy(x => x.Id);
    }

    var childrenByParent = byId.Values
        .Where(x => x.ParentId.HasValue && byId.ContainsKey(x.ParentId.Value))
        .GroupBy(x => x.ParentId!.Value)
        .ToDictionary(g => g.Key, g => SortRows(g).ToList());

    var roots = SortRows(byId.Values
        .Where(x => !x.ParentId.HasValue || !byId.ContainsKey(x.ParentId.Value)))
        .ToList();

    var result = new List<HierarchyRow>();
    var visited = new HashSet<int>();

    void Visit(WorkItemRow row, int level)
    {
        if (!visited.Add(row.Id))
            return;

        result.Add(new HierarchyRow { Item = row, Level = level });

        if (!childrenByParent.TryGetValue(row.Id, out var children))
            return;

        foreach (var child in children)
            Visit(child, level + 1);
    }

    foreach (var root in roots)
        Visit(root, 0);

    foreach (var row in SortRows(byId.Values.Where(x => !visited.Contains(x.Id))))
        Visit(row, 0);

    return result;
}

static (DateTime Start, DateTime End) ResolveGanttDates(WorkItemRow item, DateTime chartStart, DateTime chartEnd)
{
    var start = (item.StartDate ?? item.ChangedDate ?? chartStart).Date;
    var end = (item.EndDate ?? item.ChangedDate ?? chartEnd).Date;

    if (end < start)
        end = start;

    return (start, end);
}

static (float Offset, float Width) GetGanttBarLayout(
    DateTime itemStart,
    DateTime itemEnd,
    DateTime chartStart,
    DateTime chartEnd,
    float timelineWidth)
{
    if (itemEnd < chartStart || itemStart > chartEnd)
        return (0f, 0f);

    var clippedStart = itemStart < chartStart ? chartStart : itemStart;
    var clippedEnd = itemEnd > chartEnd ? chartEnd : itemEnd;

    var totalDays = Math.Max(1, (chartEnd - chartStart).Days + 1);
    var dayWidth = timelineWidth / totalDays;

    var offset = (float)((clippedStart - chartStart).Days * dayWidth);
    var width = (float)Math.Max(2f, ((clippedEnd - clippedStart).Days + 1) * dayWidth);

    if (offset + width > timelineWidth)
        width = Math.Max(0f, timelineWidth - offset);

    return (offset, width);
}

static string GetGanttBarColor(string state)
{
    var normalized = (state ?? "").Trim().ToLowerInvariant();

    if (normalized is "done" or "closed" or "resolved" or "completed")
        return Colors.Green.Lighten3;

    if (normalized is "active" or "in progress" or "committed")
        return Colors.Blue.Lighten3;

    if (normalized is "new" or "to do" or "todo")
        return Colors.Grey.Lighten2;

    if (normalized is "removed" or "cut" or "blocked")
        return Colors.Red.Lighten3;

    return Colors.Blue.Lighten4;
}

static string TruncateForGantt(string value, int maxLength)
{
    if (string.IsNullOrWhiteSpace(value))
        return "";

    var trimmed = value.Trim();
    if (trimmed.Length <= maxLength)
        return trimmed;

    var headLength = Math.Max(0, maxLength - 3);
    return trimmed[..headLength] + "...";
}

static string? GetPlannedRangeLabel(DateTime? startDate, DateTime? endDate)
{
    if (!startDate.HasValue && !endDate.HasValue)
        return null;

    if (startDate.HasValue && endDate.HasValue)
        return $"Plan {startDate:yyyy-MM-dd} to {endDate:yyyy-MM-dd}";

    if (startDate.HasValue)
        return $"Plan start {startDate:yyyy-MM-dd}";

    return $"Plan end {endDate:yyyy-MM-dd}";
}

static void GeneratePdfReport(ReportModel model, string outPdfPath)
{
    QuestPDF.Settings.License = LicenseType.Community;

    var scopedCount = model.Items.Count(x => x.IsInScope);
    var contextCount = model.Items.Count - scopedCount;
    var hierarchyRows = BuildHierarchyRows(model.Items);
    var defaultChartStart = model.From.Date;
    var defaultChartEnd = model.To.Date;
    const float ganttLabelWidth = 220f;
    const float ganttTimelineWidth = 300f;

    var ganttRows = hierarchyRows
        .Where(x => x.Item.IsInScope)
        .Select(x =>
        {
            var (start, end) = ResolveGanttDates(x.Item, defaultChartStart, defaultChartEnd);
            return (Hierarchy: x, Start: start, End: end);
        })
        .ToList();

    var chartStart = defaultChartStart;
    var chartEnd = defaultChartEnd;
    if (ganttRows.Count > 0)
    {
        var minStart = ganttRows.Min(x => x.Start);
        var maxEnd = ganttRows.Max(x => x.End);
        if (minStart < chartStart)
            chartStart = minStart;
        if (maxEnd > chartEnd)
            chartEnd = maxEnd;
    }

    Document.Create(document =>
    {
        document.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(20);
            page.DefaultTextStyle(text => text.FontSize(10));

            page.Header().Column(column =>
            {
                column.Spacing(2);
                column.Item().Text("Azure DevOps Delivery Report").FontSize(18).Bold();
                column.Item().Text($"Org: {model.Org}");
                column.Item().Text($"Project: {model.Project}");
                column.Item().Text($"Iteration: {model.IterationPath}");
                column.Item().Text($"Range: {model.From:yyyy-MM-dd} - {model.To:yyyy-MM-dd}");
                column.Item().Text($"Generated (UTC): {model.GeneratedUtc:yyyy-MM-dd HH:mm}").FontSize(9).FontColor(Colors.Grey.Darken1);
                column.Item().Text($"Total items in range: {scopedCount}").FontSize(9).FontColor(Colors.Grey.Darken1);
                if (contextCount > 0)
                    column.Item().Text($"Parent context items: {contextCount}").FontSize(9).FontColor(Colors.Grey.Darken1);
            });

            page.Content().PaddingTop(10).Column(column =>
            {
                column.Spacing(6);

                column.Item().Text("Work Items").SemiBold().FontSize(12);

                foreach (var row in hierarchyRows)
                {
                    var wi = row.Item;
                    var changedText = wi.ChangedDate?.ToString("yyyy-MM-dd HH:mm") ?? "-";
                    var assignee = string.IsNullOrWhiteSpace(wi.AssignedTo) ? "Unassigned" : wi.AssignedTo;
                    var plannedRange = GetPlannedRangeLabel(wi.StartDate, wi.EndDate);
                    var detailsText = $"{wi.Type} | {wi.State} | {assignee}";
                    if (!string.IsNullOrWhiteSpace(plannedRange))
                        detailsText = $"{detailsText} | {plannedRange}";

                    column.Item()
                        .PaddingLeft(row.Level * 14)
                        .Border(1)
                        .BorderColor(Colors.Grey.Lighten2)
                        .Background(row.Level == 0 ? Colors.White : Colors.Grey.Lighten5)
                        .Padding(6)
                        .Column(item =>
                        {
                            item.Spacing(3);

                            item.Item().Row(line =>
                            {
                                line.RelativeItem().Text(text =>
                                {
                                    text.Span($"#{wi.Id} ").SemiBold();
                                    text.Span(wi.Title);
                                    if (!wi.IsInScope)
                                        text.Span(" [parent]").FontSize(8).FontColor(Colors.Grey.Darken1);
                                });
                                line.ConstantItem(120).AlignRight().Text(changedText).FontSize(9).FontColor(Colors.Grey.Darken1);
                            });

                            item.Item().Text(detailsText)
                                .FontSize(9)
                                .FontColor(Colors.Grey.Darken2);
                        });
                }

                column.Item().PaddingTop(8).Text("Gantt Chart").SemiBold().FontSize(12);

                if (ganttRows.Count == 0)
                {
                    column.Item().Text("No in-scope items available for timeline.")
                        .FontSize(9)
                        .FontColor(Colors.Grey.Darken1);
                }
                else
                {
                    var totalDays = Math.Max(1, (chartEnd - chartStart).Days + 1);
                    var midDate = chartStart.AddDays(totalDays / 2);

                    column.Item().Row(header =>
                    {
                        header.ConstantItem(ganttLabelWidth).Text("Work Item").SemiBold().FontSize(9);
                        header.ConstantItem(ganttTimelineWidth).Column(timeline =>
                        {
                            timeline.Item().Row(scale =>
                            {
                                scale.ConstantItem(ganttTimelineWidth / 3f)
                                    .AlignLeft()
                                    .Text($"{chartStart:MM-dd}")
                                    .FontSize(8)
                                    .FontColor(Colors.Grey.Darken1);

                                scale.ConstantItem(ganttTimelineWidth / 3f)
                                    .AlignCenter()
                                    .Text($"{midDate:MM-dd}")
                                    .FontSize(8)
                                    .FontColor(Colors.Grey.Darken1);

                                scale.ConstantItem(ganttTimelineWidth / 3f)
                                    .AlignRight()
                                    .Text($"{chartEnd:MM-dd}")
                                    .FontSize(8)
                                    .FontColor(Colors.Grey.Darken1);
                            });

                            timeline.Item().Height(1).Background(Colors.Grey.Lighten2);
                        });
                    });

                    foreach (var ganttRow in ganttRows)
                    {
                        var wi = ganttRow.Hierarchy.Item;
                        var label = $"#{wi.Id} {TruncateForGantt(wi.Title, 42)}";
                        var (offset, width) = GetGanttBarLayout(
                            ganttRow.Start,
                            ganttRow.End,
                            chartStart,
                            chartEnd,
                            ganttTimelineWidth);
                        var trailing = Math.Max(0f, ganttTimelineWidth - offset - width);

                        column.Item().Row(line =>
                        {
                            line.ConstantItem(ganttLabelWidth)
                                .PaddingLeft(ganttRow.Hierarchy.Level * 8)
                                .PaddingRight(6)
                                .Text(label)
                                .FontSize(8);

                            line.ConstantItem(ganttTimelineWidth)
                                .Height(14)
                                .Border(1)
                                .BorderColor(Colors.Grey.Lighten2)
                                .Row(timeline =>
                                {
                                    if (offset > 0f)
                                        timeline.ConstantItem(offset);

                                    if (width > 0f)
                                        timeline.ConstantItem(width).Background(GetGanttBarColor(wi.State));

                                    if (trailing > 0f)
                                        timeline.ConstantItem(trailing);
                                });
                        });
                    }
                }
            });

            page.Footer()
                .AlignRight()
                .Text(text =>
                {
                    text.Span("Page ");
                    text.CurrentPageNumber();
                    text.Span(" / ");
                    text.TotalPages();
                });
        });
    }).GeneratePdf(outPdfPath);
}

static JsonSerializerOptions JsonOptions()
{
    return new JsonSerializerOptions
    {
        PropertyNameCaseInsensitive = true
    };
}

static string EscapeWiql(string s) => s.Replace("'", "''");

static async Task EnsureSuccess(HttpResponseMessage resp)
{
    if (resp.IsSuccessStatusCode) return;

    var body = await resp.Content.ReadAsStringAsync();
    throw new InvalidOperationException($"ADO request failed: {(int)resp.StatusCode} {resp.ReasonPhrase}\n{body}");
}

static string RequireEnv(string name)
{
    var v = Environment.GetEnvironmentVariable(name);
    if (!string.IsNullOrWhiteSpace(v))
        return v!;

    v = TryGetDotEnvValue(name);
    if (!string.IsNullOrWhiteSpace(v))
        return v!;

    throw new InvalidOperationException(
        $"Missing environment variable: {name}. Set it in your shell/IDE run configuration or in a .env file.");
}

static string? Env(string name) => Environment.GetEnvironmentVariable(name);

static string? TryGetDotEnvValue(string name)
{
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    foreach (var path in EnumerateDotEnvPaths())
    {
        if (!seen.Add(path) || !File.Exists(path))
            continue;

        foreach (var rawLine in File.ReadLines(path))
        {
            if (!TryParseDotEnvLine(rawLine, out var key, out var value))
                continue;

            if (string.Equals(key, name, StringComparison.Ordinal))
                return value;
        }
    }

    return null;
}

static IEnumerable<string> EnumerateDotEnvPaths()
{
    yield return Path.Combine(Directory.GetCurrentDirectory(), ".env");
    yield return Path.Combine(AppContext.BaseDirectory, ".env");

    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (dir is not null)
    {
        yield return Path.Combine(dir.FullName, ".env");
        dir = dir.Parent;
    }
}

static bool TryParseDotEnvLine(string line, out string key, out string value)
{
    key = "";
    value = "";

    var trimmed = line.Trim();
    if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith('#'))
        return false;

    if (trimmed.StartsWith("export ", StringComparison.Ordinal))
        trimmed = trimmed["export ".Length..].TrimStart();

    var separator = trimmed.IndexOf('=');
    if (separator <= 0)
        return false;

    key = trimmed[..separator].Trim();
    value = trimmed[(separator + 1)..].Trim();

    if (value.Length >= 2)
    {
        var quoted =
            (value[0] == '"' && value[^1] == '"') ||
            (value[0] == '\'' && value[^1] == '\'');
        if (quoted)
            value = value[1..^1];
    }

    return !string.IsNullOrWhiteSpace(key);
}

// ---------------------------
// JSON DTOs (minimal)
// ---------------------------
sealed class WiqlResponse
{
    [JsonPropertyName("workItems")]
    public List<WiqlWorkItemRef> WorkItems { get; set; } = new();
}
sealed class WiqlWorkItemRef
{
    [JsonPropertyName("id")]
    public int Id { get; set; }
}

sealed class WorkItemsResponse
{
    [JsonPropertyName("value")]
    public List<WorkItemDto> Value { get; set; } = new();
}
sealed class WorkItemDto
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("fields")]
    public Dictionary<string, JsonElement> Fields { get; set; } = new();

    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [JsonPropertyName("relations")]
    public List<WorkItemRelationDto> Relations { get; set; } = new();
}

sealed class WorkItemRelationDto
{
    [JsonPropertyName("rel")]
    public string Rel { get; set; } = "";

    [JsonPropertyName("url")]
    public string Url { get; set; } = "";
}

sealed class ClassificationNodeResponse
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("attributes")]
    public ClassificationNodeAttributes Attributes { get; set; } = new();
}

sealed class ClassificationNodeAttributes
{
    [JsonPropertyName("startDate")]
    public DateTime? StartDate { get; set; }

    [JsonPropertyName("finishDate")]
    public DateTime? FinishDate { get; set; }
}

// ---------------------------
// Report Model
// ---------------------------
sealed class ReportModel
{
    public string Org { get; set; } = "";
    public string Project { get; set; } = "";
    public string IterationPath { get; set; } = "";
    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public DateTime GeneratedUtc { get; set; }
    public List<WorkItemRow> Items { get; set; } = new();
}

sealed class WorkItemRow
{
    public int Id { get; set; }
    public string Title { get; set; } = "";
    public string Type { get; set; } = "";
    public string State { get; set; } = "";
    public string AssignedTo { get; set; } = "";
    public DateTime? ChangedDate { get; set; }
    public DateTime? StartDate { get; set; }
    public DateTime? EndDate { get; set; }
    public string Url { get; set; } = "";
    public int? ParentId { get; set; }
    public bool IsInScope { get; set; } = true;
}

sealed class HierarchyRow
{
    public WorkItemRow Item { get; set; } = new();
    public int Level { get; set; }
}
