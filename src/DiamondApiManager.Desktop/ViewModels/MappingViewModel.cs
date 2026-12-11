using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiamondApiManager.Application.Abstractions;
using DiamondApiManager.Application.Common;
using DiamondApiManager.Application.Mapping;
using DiamondApiManager.Application.Testing;
using DiamondApiManager.Desktop.Services;
using DiamondApiManager.Domain.Companies;
using DiamondApiManager.Domain.Diamonds;
using DiamondApiManager.Domain.Mapping;

namespace DiamondApiManager.Desktop.ViewModels;

public sealed partial class MappingRow : ObservableObject
{
    [ObservableProperty] private string? _canonicalField;
    [ObservableProperty] private string? _companyPath;
    [ObservableProperty] private bool _isRequired;
    [ObservableProperty] private string? _defaultValue;
    [ObservableProperty] private ValueTransform _transform;
    [ObservableProperty] private string? _valueMapText;
    [ObservableProperty] private bool _writeAsString;
    [ObservableProperty] private string? _previewValue;
    [ObservableProperty] private string? _problem;

    public static MappingRow From(FieldMapping f) => new()
    {
        CanonicalField = f.CanonicalField,
        CompanyPath = f.CompanyPath,
        IsRequired = f.IsRequired,
        DefaultValue = f.DefaultValue,
        Transform = f.Transform,
        WriteAsString = f.WriteAsString,
        ValueMapText = string.Join("; ", f.ValueMap.Select(kv => $"{kv.Key}={kv.Value}"))
    };

    public FieldMapping ToMapping()
    {
        var fm = new FieldMapping(CanonicalField?.Trim() ?? "", CompanyPath?.Trim() ?? "", IsRequired)
        {
            DefaultValue = string.IsNullOrWhiteSpace(DefaultValue) ? null : DefaultValue.Trim(),
            Transform = Transform,
            WriteAsString = WriteAsString
        };
        foreach (var pair in (ValueMapText ?? "").Split([';', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            fm.ValueMap[pair[..eq].Trim()] = pair[(eq + 1)..].Trim();
        }
        if (fm.ValueMap.Count > 0 && fm.Transform == ValueTransform.None) fm.Transform = ValueTransform.ValueMap;
        return fm;
    }
}

public sealed record PreviewField(string Field, string? Value, string? Problem);

/// <summary>Visual field mapping between our canonical fields and a company's JSON, with live preview.</summary>
public sealed partial class MappingViewModel(ICompanyRepository repo, MappingEngine engine, IDialogService dialogs, AppState state) : PageViewModel
{
    public override string Title => "Field Mapping";
    public override string Subtitle => "Tell the application which company field holds each of our diamond fields";

    public ObservableCollection<Company> Companies { get; } = [];
    public ObservableCollection<MappingRow> Rows { get; } = [];
    public ObservableCollection<PreviewField> Preview { get; } = [];

    public static IReadOnlyList<string> CanonicalFieldNames { get; } =
        CanonicalFields.All.Select(f => f.Name).Concat(["Extra:Girdle", "Extra:Culet", "Extra:Comments"]).ToList();
    public static ValueTransform[] Transforms { get; } = Enum.GetValues<ValueTransform>();
    public IReadOnlyList<string> Adapters { get; } = ["(none)", .. engine.AdapterNames];

    [ObservableProperty] private Company? _selectedCompany;
    [ObservableProperty] private bool _isPost;
    [ObservableProperty] private string? _sampleJson;
    [ObservableProperty] private string? _recordsPath;
    [ObservableProperty] private string? _outboundPreview;
    [ObservableProperty] private string? _previewError;
    [ObservableProperty] private bool _keepUnmapped = true;
    [ObservableProperty] private string _adapter = "(none)";
    [ObservableProperty] private MappingRow? _selectedRow;
    [ObservableProperty] private bool _hasEndpoint;
    [ObservableProperty] private string? _noEndpointText;

    public string DirectionText => IsPost ? "Upload (POST): our field → company field" : "Download (GET): company field → our field";

    public override async Task OnNavigatedToAsync(object? parameter)
    {
        var keep = parameter as Guid? ?? SelectedCompany?.Id;
        Companies.Clear();
        foreach (var c in await repo.GetAllAsync()) Companies.Add(c);
        SelectedCompany = Companies.FirstOrDefault(c => c.Id == keep) ?? Companies.FirstOrDefault();
    }

    partial void OnSelectedCompanyChanged(Company? value) => LoadProfile();
    partial void OnIsPostChanged(bool value)
    {
        OnPropertyChanged(nameof(DirectionText));
        LoadProfile();
    }

    private ApiEndpointConfig? Endpoint => IsPost ? SelectedCompany?.PostApi : SelectedCompany?.GetApi;

    private void LoadProfile()
    {
        Rows.Clear();
        Preview.Clear();
        OutboundPreview = null;
        PreviewError = null;
        var ep = Endpoint;
        HasEndpoint = ep is not null;
        NoEndpointText = SelectedCompany is null ? "Add a company first."
            : $"{SelectedCompany.Name} has no {(IsPost ? "upload (POST)" : "download (GET)")} API configured yet. Set it up in API Configuration first.";
        if (ep is null) return;
        foreach (var f in ep.Mapping.Fields) Rows.Add(MappingRow.From(f));
        KeepUnmapped = ep.Mapping.KeepUnmappedAsAttributes;
        Adapter = string.IsNullOrWhiteSpace(ep.Mapping.AdapterName) ? "(none)" : ep.Mapping.AdapterName!;
        SampleJson = ep.SampleJson;
        RecordsPath = ep.RecordsPath;
        RefreshPreview();
    }

    private MappingProfile BuildProfile() => new()
    {
        Fields = Rows.Where(r => !string.IsNullOrWhiteSpace(r.CanonicalField) || !string.IsNullOrWhiteSpace(r.CompanyPath)).Select(r => r.ToMapping()).ToList(),
        KeepUnmappedAsAttributes = KeepUnmapped,
        AdapterName = Adapter == "(none)" ? null : Adapter
    };

    private List<string> Check()
    {
        var problems = new List<string>();
        foreach (var r in Rows) r.Problem = null;
        foreach (var r in Rows)
        {
            if (string.IsNullOrWhiteSpace(r.CanonicalField) && string.IsNullOrWhiteSpace(r.CompanyPath)) continue;
            if (string.IsNullOrWhiteSpace(r.CanonicalField) || !CanonicalFields.IsKnownOrExtra(r.CanonicalField.Trim()))
                r.Problem = "Choose one of our fields (or Extra:Name).";
            else if (string.IsNullOrWhiteSpace(r.CompanyPath))
                r.Problem = "Enter the company's field name / path.";
            else if (!JsonPath.IsValid(r.CompanyPath, out var err))
                r.Problem = err;
            if (r.Problem is not null) problems.Add($"{r.CanonicalField ?? "(row)"}: {r.Problem}");
        }
        foreach (var dup in Rows.Where(r => !string.IsNullOrWhiteSpace(r.CanonicalField))
                     .GroupBy(r => r.CanonicalField!.Trim(), StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            problems.Add($"'{dup.Key}' is mapped more than once.");
        return problems;
    }

    [RelayCommand]
    private void RefreshPreview()
    {
        Preview.Clear();
        PreviewError = null;
        OutboundPreview = null;
        var problems = Check();
        var profile = BuildProfile();
        try
        {
            if (!IsPost)
            {
                if (string.IsNullOrWhiteSpace(SampleJson))
                {
                    PreviewError = "Paste an example response from the company in 'Example JSON' to see a live preview.";
                    return;
                }
                var root = JsonNode.Parse(SampleJson);
                var records = MappingEngine.ExtractRecords(root, RecordsPath);
                if (records.Count == 0)
                {
                    PreviewError = $"No diamond records found at records path '{RecordsPath}'.";
                    return;
                }
                var d = engine.ToCanonical(records[0], profile, SelectedCompany?.Code);
                DiamondValidator.Validate(d, MappingEngine.RequiredFields(profile));
                foreach (var row in Rows)
                    row.PreviewValue = string.IsNullOrWhiteSpace(row.CanonicalField) ? null : Format(d.GetValue(row.CanonicalField.Trim()));
                foreach (var f in CanonicalFields.All.Where(f => f.Name != CanonicalFields.FinalPrice))
                    Preview.Add(new PreviewField(f.DisplayName, Format(d.GetValue(f.Name)), null));
                foreach (var (k, v) in d.AdditionalAttributes) Preview.Add(new PreviewField("Extra: " + k, v, null));
                if (!d.IsValid) PreviewError = "Problems with the first record: " + d.ValidationSummary;
            }
            else
            {
                var sample = state.DownloadedDiamonds.FirstOrDefault() ?? ConnectionTestService.SampleDiamond();
                var result = engine.ToCompanyJson(sample, profile);
                OutboundPreview = JsonDefaults.Pretty(result.Json);
                foreach (var row in Rows)
                    row.PreviewValue = string.IsNullOrWhiteSpace(row.CanonicalField) ? null : Format(sample.GetValue(row.CanonicalField.Trim()));
                if (!result.IsValid) PreviewError = string.Join(" ", result.Errors);
            }
        }
        catch (JsonException ex)
        {
            PreviewError = "The example JSON is not valid: " + ex.Message;
        }
        if (problems.Count > 0) PreviewError = string.Join(" ", problems) + (PreviewError is null ? "" : " " + PreviewError);
    }

    private static string? Format(object? v) => v switch
    {
        null => null,
        decimal d => ValueConverter.FormatDecimal(d),
        _ => v.ToString()
    };

    [RelayCommand]
    private void AddRow()
    {
        var row = new MappingRow();
        Rows.Add(row);
        SelectedRow = row;
    }

    [RelayCommand]
    private void RemoveRow(MappingRow? row)
    {
        row ??= SelectedRow;
        if (row is not null) Rows.Remove(row);
        RefreshPreview();
    }

    /// <summary>Reads the example JSON and proposes a mapping for every field whose name we recognise.</summary>
    [RelayCommand]
    private void AutoDetect()
    {
        if (IsPost)
        {
            if (Rows.Count == 0)
                foreach (var f in new[] { CanonicalFields.StockNumber, CanonicalFields.Carat, CanonicalFields.Shape, CanonicalFields.Color, CanonicalFields.Clarity, CanonicalFields.Lab, CanonicalFields.CertificateNumber, CanonicalFields.FinalPrice, CanonicalFields.Currency })
                    Rows.Add(new MappingRow { CanonicalField = f, CompanyPath = ToSnake(f), IsRequired = f is CanonicalFields.StockNumber or CanonicalFields.FinalPrice });
            ShowBanner("A starting mapping was created. Change the company field names to match the company's API documentation.", BannerKind.Info);
            RefreshPreview();
            return;
        }
        try
        {
            var root = JsonNode.Parse(SampleJson ?? "");
            if (string.IsNullOrWhiteSpace(RecordsPath)) RecordsPath = GuessRecordsPath(root);
            var record = MappingEngine.ExtractRecords(root, RecordsPath).FirstOrDefault();
            if (record is null) { ShowBanner("No records found in the example JSON.", BannerKind.Warning); return; }
            var added = 0;
            foreach (var (path, leaf) in Leaves(record, ""))
            {
                var guess = CanonicalFields.Guess(leaf) ?? CanonicalFields.Guess(path.Replace(".", "_"));
                if (guess is null || guess == CanonicalFields.FinalPrice) continue;
                if (Rows.Any(r => string.Equals(r.CanonicalField, guess, StringComparison.OrdinalIgnoreCase))) continue;
                Rows.Add(new MappingRow { CanonicalField = guess, CompanyPath = path, IsRequired = guess is CanonicalFields.StockNumber or CanonicalFields.Price });
                added++;
            }
            ShowBanner(added > 0 ? $"{added} field(s) recognised automatically. Please review them before saving." : "No new fields could be recognised automatically.", added > 0 ? BannerKind.Success : BannerKind.Info);
        }
        catch (JsonException ex)
        {
            ShowBanner("The example JSON is not valid: " + ex.Message, BannerKind.Error);
        }
        RefreshPreview();
    }

    private static string ToSnake(string s) => string.Concat(s.Select((c, i) => i > 0 && char.IsUpper(c) ? "_" + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

    private static string GuessRecordsPath(JsonNode? root)
    {
        if (root is JsonArray) return "";
        if (root is not JsonObject obj) return "";
        foreach (var (k, v) in obj)
        {
            if (v is JsonArray) return k;
            if (v is JsonObject inner)
                foreach (var (k2, v2) in inner)
                    if (v2 is JsonArray) return $"{k}.{k2}";
        }
        return "";
    }

    private static IEnumerable<(string Path, string Leaf)> Leaves(JsonNode node, string prefix)
    {
        if (node is JsonObject obj)
        {
            foreach (var (k, v) in obj)
            {
                var p = prefix.Length == 0 ? k : $"{prefix}.{k}";
                if (v is JsonObject) foreach (var x in Leaves(v, p)) yield return x;
                else if (v is not JsonArray) yield return (p, k);
            }
        }
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (SelectedCompany is null) return;
        var problems = Check();
        if (problems.Count > 0)
        {
            ShowBanner("Please fix these first: " + string.Join(" ", problems), BannerKind.Error);
            return;
        }
        var company = await repo.GetAsync(SelectedCompany.Id);
        var ep = IsPost ? company?.PostApi : company?.GetApi;
        if (company is null || ep is null) return;
        ep.Mapping = BuildProfile();
        ep.SampleJson = string.IsNullOrWhiteSpace(SampleJson) ? null : SampleJson;
        if (!IsPost) ep.RecordsPath = RecordsPath?.Trim() ?? "";
        try
        {
            await repo.SaveAsync(company);
        }
        catch (InvalidOperationException ex)
        {
            ShowBanner(ex.Message, BannerKind.Error);
            return;
        }
        var idx = Companies.IndexOf(SelectedCompany);
        if (idx >= 0)
        {
            var reloaded = (await repo.GetAsync(company.Id))!;
            Companies[idx] = reloaded;
            SelectedCompany = reloaded;
        }
        state.NotifyCompaniesChanged();
        ShowBanner($"Mapping for '{company.Name}' ({(IsPost ? "upload" : "download")}) saved.", BannerKind.Success);
    }

    [RelayCommand]
    private void ExportMapping()
    {
        if (SelectedCompany is null) return;
        var path = dialogs.SaveFile("Export mapping", "Mapping file (*.json)|*.json",
            $"{SelectedCompany.Code}-{(IsPost ? "upload" : "download")}-mapping.json");
        if (path is null) return;
        File.WriteAllText(path, JsonSerializer.Serialize(BuildProfile(), JsonDefaults.Options));
        ShowBanner($"Mapping exported to {path}", BannerKind.Success);
    }

    [RelayCommand]
    private void ImportMapping()
    {
        var path = dialogs.OpenFile("Import mapping", "Mapping file (*.json)|*.json");
        if (path is null) return;
        try
        {
            var profile = JsonSerializer.Deserialize<MappingProfile>(File.ReadAllText(path), JsonDefaults.Options)
                          ?? throw new JsonException("Empty file.");
            Rows.Clear();
            foreach (var f in profile.Fields) Rows.Add(MappingRow.From(f));
            KeepUnmapped = profile.KeepUnmappedAsAttributes;
            Adapter = string.IsNullOrWhiteSpace(profile.AdapterName) ? "(none)" : profile.AdapterName!;
            RefreshPreview();
            ShowBanner("Mapping imported. Review it and click Save to keep it.", BannerKind.Info);
        }
        catch (JsonException ex)
        {
            ShowBanner("This file is not a valid mapping: " + ex.Message, BannerKind.Error);
        }
    }
}
