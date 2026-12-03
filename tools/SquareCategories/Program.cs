using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

const string SquareVersion = "2025-01-23";
const string StoreBase = "https://gatheringsonora.square.site";
const string StartMarker = "<!-- categories:start -->";
const string EndMarker = "<!-- categories:end -->";
const string JsonLdStart = "<!-- categories-jsonld:start -->";
const string JsonLdEnd = "<!-- categories-jsonld:end -->";
const string PublicProducts =
    "https://gatheringsonora.square.site/app/store/api/v28/editor/users/146934706/sites/462738299182481767/products?per_page=50&categories[]=";

if (args.Contains("--self-test"))
{
    return SelfTest();
}

var unknown = args.Where(a => a != "--apply").ToArray();
if (unknown.Length > 0)
{
    Console.Error.WriteLine("Unknown argument. Run with no arguments for a dry run, or pass --apply to write files.");
    return 2;
}

var apply = args.Contains("--apply");
var rootEarly = FindRepoRoot();
var tilesPath = rootEarly is null ? null : Path.Combine(rootEarly, "data", "categories.json");
if (tilesPath is not null && File.Exists(tilesPath) && File.ReadAllText(tilesPath).Contains("\"tiles\"", StringComparison.Ordinal))
{
    try
    {
        if (!apply)
        {
            await PrintTilePlan(tilesPath);
            return 0;
        }

        await RefreshTiles(rootEarly!, tilesPath);
        return 0;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine(ex.Message);
        return 1;
    }
}

var token = Environment.GetEnvironmentVariable("SQUARE_ACCESS_TOKEN");
if (string.IsNullOrWhiteSpace(token))
{
    Console.Error.WriteLine("Set the SQUARE_ACCESS_TOKEN environment variable. The token is not printed.");
    return 2;
}

token = token.Trim();
var root = FindRepoRoot() ?? throw new InvalidOperationException(
    "Could not find the site root. Run this from the gatheringsonora-site folder.");

try
{
    var categories = await LoadVisibleCategories(token);
    var plan = categories.Select(c => new PlannedCategory(
        c.Id,
        MarketingName(c.Name),
        CategoryUrl(c.Name, c.Id),
        c.ImageIds.FirstOrDefault(),
        null)).ToList();

    if (!apply)
    {
        PrintPlan(root, plan);
        return 0;
    }

    await Apply(root, plan, token);
    Console.WriteLine($"Updated {plan.Count} categories in data/categories.json and index.html.");
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(Scrub(ex.Message, token));
    return 1;
}

static async Task PrintTilePlan(string dataPath)
{
    var tiles = ReadTiles(dataPath);
    Console.WriteLine("Dry run. Homepage tiles would be rechecked with GET requests only. Pass --apply to write.");
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    foreach (var tile in tiles)
    {
        if (await PinnedImageIsLive(http, tile))
        {
            Console.WriteLine($"- {tile.Name}: keep pinned image {tile.SquareImageId} ({tile.ItemName}).");
            continue;
        }

        var pick = await PickLiveProduct(http, tile.CategoryId);
        if (pick is null)
        {
            Console.WriteLine($"- {tile.Name}: no visible in-stock item with an image. Placeholder would stay.");
            continue;
        }

        Console.WriteLine($"- {tile.Name}: {pick.ItemName} ({pick.ItemId}), image {pick.ImageId}");
    }

    Console.WriteLine("Deals, Clearance Item, Homestead, and Local are not added.");
}

static async Task RefreshTiles(string root, string dataPath)
{
    var tiles = ReadTiles(dataPath);
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    var siteCategories = new List<SiteCategory>();
    foreach (var tile in tiles)
    {
        if (await PinnedImageIsLive(http, tile))
        {
            Console.WriteLine($"{tile.Name}: pinned image {tile.SquareImageId} is still live. Left unchanged.");
            siteCategories.Add(ToSiteCategory(tile));
            continue;
        }

        var pick = await PickLiveProduct(http, tile.CategoryId);
        if (pick is null)
        {
            tile.Note = "No visible in-stock item with a live image. Placeholder left in place.";
            Console.WriteLine($"{tile.Name}: no live product image. Left unchanged.");
        }
        else
        {
            using var image = await http.GetAsync(pick.ImageUrl);
            if (image.StatusCode != HttpStatusCode.OK)
            {
                tile.Note = "Image URL did not return 200. Placeholder left in place.";
                Console.WriteLine($"{tile.Name}: image for {pick.ItemName} returned {(int)image.StatusCode}.");
            }
            else
            {
                var relative = "assets/categories/" + Slug(tile.Name) + ".jpg";
                var dest = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                await File.WriteAllBytesAsync(dest, await image.Content.ReadAsByteArrayAsync());
                var size = ImageSize(dest);
                var previousImage = tile.SquareImageId;
                tile.Image = relative;
                tile.Width = size?.Width ?? tile.Width;
                tile.Height = size?.Height ?? tile.Height;
                tile.SquareItemId = pick.ItemId;
                tile.SquareImageId = pick.ImageId;
                tile.ItemName = pick.ItemName;
                tile.ImageUrl = pick.ImageUrl;
                if (!string.Equals(previousImage, pick.ImageId, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(tile.Alt))
                {
                    tile.Alt = pick.ItemName;
                }

                tile.Note = null;
                Console.WriteLine($"{tile.Name}: {pick.ItemName} ({pick.ItemId}), image {pick.ImageId}");
            }
        }

        siteCategories.Add(ToSiteCategory(tile));
    }

    var file = new TileFile
    {
        Source = "square-public-products",
        Store = StoreBase,
        GeneratedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
        Tiles = tiles
    };
    var json = JsonSerializer.Serialize(file, new JsonSerializerOptions
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    }) + "\n";
    await File.WriteAllTextAsync(dataPath, json, new UTF8Encoding(false));
    var indexPath = Path.Combine(root, "index.html");
    var html = await File.ReadAllTextAsync(indexPath);
    html = ReplaceJsonLd(ReplaceGrid(html, siteCategories), siteCategories);
    await File.WriteAllTextAsync(indexPath, html, new UTF8Encoding(false));
}

static List<HomeTile> ReadTiles(string dataPath)
{
    using var doc = JsonDocument.Parse(File.ReadAllText(dataPath));
    if (!doc.RootElement.TryGetProperty("tiles", out var tiles) || tiles.ValueKind != JsonValueKind.Array)
    {
        throw new InvalidOperationException("data/categories.json has no tiles list.");
    }

    var list = new List<HomeTile>();
    foreach (var tile in tiles.EnumerateArray())
    {
        list.Add(new HomeTile
        {
            Name = MarketingName(tile.TryGetProperty("name", out var name) ? name.GetString() ?? "" : ""),
            Url = tile.TryGetProperty("url", out var url) ? url.GetString() ?? "" : "",
            CategoryId = tile.TryGetProperty("categoryId", out var id) ? id.GetString() ?? "" : "",
            Image = tile.TryGetProperty("image", out var image) ? image.GetString() : null,
            Alt = tile.TryGetProperty("alt", out var alt) ? alt.GetString() ?? "" : "",
            Width = tile.TryGetProperty("width", out var width) && width.TryGetInt32(out var w) ? w : null,
            Height = tile.TryGetProperty("height", out var height) && height.TryGetInt32(out var h) ? h : null,
            SquareItemId = tile.TryGetProperty("squareItemId", out var item) ? item.GetString() : null,
            SquareImageId = tile.TryGetProperty("squareImageId", out var imageId) ? imageId.GetString() : null,
            ItemName = tile.TryGetProperty("itemName", out var itemName) ? itemName.GetString() : null,
            ImageUrl = tile.TryGetProperty("imageUrl", out var imageUrl) ? imageUrl.GetString() : null,
            Note = tile.TryGetProperty("note", out var note) ? note.GetString() : null,
            Pinned = tile.TryGetProperty("pinned", out var pinned) && pinned.ValueKind == JsonValueKind.True ? true : null
        });
    }

    return list;
}

static SiteCategory ToSiteCategory(HomeTile tile)
{
    return new SiteCategory
    {
        Id = tile.CategoryId,
        Name = MarketingName(tile.Name),
        Url = tile.Url,
        Image = tile.Image,
        Alt = string.IsNullOrWhiteSpace(tile.Alt) ? tile.Name : tile.Alt,
        Width = tile.Width,
        Height = tile.Height
    };
}

static async Task<bool> PinnedImageIsLive(HttpClient http, HomeTile tile)
{
    if (tile.Pinned != true || string.IsNullOrWhiteSpace(tile.ImageUrl))
    {
        return false;
    }

    using var response = await http.GetAsync(tile.ImageUrl, HttpCompletionOption.ResponseHeadersRead);
    return response.StatusCode == HttpStatusCode.OK;
}

static async Task<LiveProduct?> PickLiveProduct(HttpClient http, string categoryId)
{
    if (string.IsNullOrWhiteSpace(categoryId)) return null;
    using var response = await http.GetAsync(PublicProducts + Uri.EscapeDataString(categoryId));
    if (response.StatusCode != HttpStatusCode.OK) return null;
    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return null;
    LiveProduct? best = null;
    var bestStock = 0;
    foreach (var item in data.EnumerateArray())
    {
        if (item.TryGetProperty("visibility", out var vis) && vis.GetString() != "visible") continue;
        if (item.TryGetProperty("badges", out var badges) && badges.TryGetProperty("out_of_stock", out var oos) && oos.ValueKind == JsonValueKind.True) continue;
        var stock = 0;
        if (item.TryGetProperty("inventory", out var inv) && inv.TryGetProperty("total", out var total) && total.TryGetInt32(out var n)) stock = n;
        if (stock <= 0) continue;
        if (!item.TryGetProperty("thumbnail", out var thumb) || !thumb.TryGetProperty("data", out var image)) continue;
        var imageUrl = image.TryGetProperty("absolute_url", out var abs) ? abs.GetString() : null;
        var imageId = image.TryGetProperty("id", out var iid) ? iid.GetString() : null;
        var itemId = item.TryGetProperty("id", out var id) ? id.GetString() : null;
        var itemName = item.TryGetProperty("name", out var nm) ? nm.GetString() : null;
        if (string.IsNullOrEmpty(imageUrl) || string.IsNullOrEmpty(imageId) || string.IsNullOrEmpty(itemId)) continue;
        if (stock <= bestStock && best is not null) continue;
        using var head = await http.GetAsync(imageUrl, HttpCompletionOption.ResponseHeadersRead);
        if (head.StatusCode != HttpStatusCode.OK) continue;
        bestStock = stock;
        best = new LiveProduct(itemId, itemName ?? itemId, imageId, imageUrl);
    }

    return best;
}

static void PrintPlan(string root, List<PlannedCategory> plan)
{
    Console.WriteLine("Dry run. Nothing will be written. Pass --apply to update the site.");
    Console.WriteLine($"Site root: {root}");
    Console.WriteLine($"Top-level categories with online visibility: {plan.Count}");
    if (plan.Count == 0)
    {
        Console.WriteLine("No matching categories. The grid would be left empty.");
    }

    foreach (var item in plan)
    {
        var file = item.ImageId is null ? "(no image_ids)" : $"assets/categories/{Slug(item.Name)}<ext>";
        Console.WriteLine($"- {item.Name} ({item.Id})");
        Console.WriteLine($"  page: {item.Url}");
        Console.WriteLine($"  image id: {item.ImageId ?? "(none)"}");
        Console.WriteLine($"  file: {file}");
    }

    Console.WriteLine("Would write data/categories.json");
    Console.WriteLine("Would update the category grid in index.html between the category markers.");
    Console.WriteLine("Would update the category ItemList used for search results.");
    Console.WriteLine("The access token was not printed.");
}

static async Task Apply(string root, List<PlannedCategory> plan, string token)
{
    using var images = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    var temp = Path.Combine(Path.GetTempPath(), "sq-cats-" + Guid.NewGuid().ToString("n"));
    Directory.CreateDirectory(temp);
    var written = new List<SiteCategory>();
    try
    {
        var urls = await ImageUrls(token, plan.Where(p => p.ImageId is not null).Select(p => p.ImageId!).Distinct().ToList());
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in plan)
        {
            string? relative = null;
            int? width = null;
            int? height = null;
            string? note = null;
            if (item.ImageId is null || !urls.TryGetValue(item.ImageId, out var imageUrl))
            {
                note = "No image_ids on this category, so no image file was downloaded.";
                Console.WriteLine($"No image for {item.Name}.");
            }
            else
            {
                using var response = await images.GetAsync(imageUrl, HttpCompletionOption.ResponseHeadersRead);
                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException(
                        $"Image download for {item.Name} failed with {(int)response.StatusCode}.");
                }

                var ext = Extension(imageUrl, response.Content.Headers.ContentType?.MediaType);
                var name = UniqueFile(Slug(item.Name) + ext, usedNames);
                var dest = Path.Combine(temp, name);
                await using (var stream = await response.Content.ReadAsStreamAsync())
                await using (var file = File.Create(dest))
                {
                    var buffer = new byte[81920];
                    long total = 0;
                    int read;
                    while ((read = await stream.ReadAsync(buffer)) > 0)
                    {
                        total += read;
                        if (total > 15_000_000)
                        {
                            throw new InvalidOperationException($"Image for {item.Name} is larger than 15 MB.");
                        }
                        await file.WriteAsync(buffer.AsMemory(0, read));
                    }
                }

                var size = ImageSize(dest);
                width = size?.Width;
                height = size?.Height;
                relative = "assets/categories/" + name;
            }

            written.Add(new SiteCategory
            {
                Id = item.Id,
                Name = item.Name,
                Url = item.Url,
                Image = relative,
                Alt = item.Name,
                Width = width,
                Height = height,
                Note = note
            });
        }

        var categoryDir = Path.Combine(root, "assets", "categories");
        Directory.CreateDirectory(categoryDir);
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in written)
        {
            if (item.Image is null) continue;
            var fileName = Path.GetFileName(item.Image);
            File.Copy(Path.Combine(temp, fileName), Path.Combine(categoryDir, fileName), overwrite: true);
            keep.Add(fileName);
        }

        foreach (var existing in Directory.GetFiles(categoryDir))
        {
            if (!keep.Contains(Path.GetFileName(existing)))
            {
                File.Delete(existing);
            }
        }

        var data = new SiteData
        {
            Source = "square-catalog",
            Store = StoreBase,
            GeneratedAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            Categories = written
        };
        var jsonPath = Path.Combine(root, "data", "categories.json");
        Directory.CreateDirectory(Path.GetDirectoryName(jsonPath)!);
        var json = JsonSerializer.Serialize(data, new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }) + "\n";
        await File.WriteAllTextAsync(jsonPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        var indexPath = Path.Combine(root, "index.html");
        var html = await File.ReadAllTextAsync(indexPath);
        var updated = ReplaceJsonLd(ReplaceGrid(html, written), written);
        await File.WriteAllTextAsync(indexPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
    finally
    {
        if (Directory.Exists(temp))
        {
            Directory.Delete(temp, recursive: true);
        }
    }
}

static async Task<List<CatalogCategory>> LoadVisibleCategories(string token)
{
    using var square = SquareClient(token);
    var all = new List<CatalogCategory>();
    string? cursor = null;
    do
    {
        var url = "https://connect.squareup.com/v2/catalog/list?types=CATEGORY";
        if (!string.IsNullOrEmpty(cursor))
        {
            url += "&cursor=" + Uri.EscapeDataString(cursor);
        }

        using var response = await square.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Square Catalog API returned {(int)response.StatusCode}. {Trim(Scrub(body, token))}");
        }

        using var doc = JsonDocument.Parse(body);
        all.AddRange(ReadCategories(doc.RootElement));
        cursor = doc.RootElement.TryGetProperty("cursor", out var c) && c.ValueKind == JsonValueKind.String
            ? c.GetString()
            : null;
    }
    while (!string.IsNullOrEmpty(cursor));

    return all.Where(Keep).ToList();
}

static async Task<Dictionary<string, string>> ImageUrls(string token, List<string> ids)
{
    var map = new Dictionary<string, string>(StringComparer.Ordinal);
    if (ids.Count == 0) return map;
    using var square = SquareClient(token);
    for (var offset = 0; offset < ids.Count; offset += 100)
    {
        var chunk = ids.Skip(offset).Take(100).ToArray();
        var payload = JsonSerializer.Serialize(new { object_ids = chunk });
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await square.PostAsync("https://connect.squareup.com/v2/catalog/batch-retrieve", content);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Square image lookup returned {(int)response.StatusCode}. {Trim(Scrub(body, token))}");
        }

        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("objects", out var objects)) continue;
        foreach (var obj in objects.EnumerateArray())
        {
            if (obj.GetProperty("type").GetString() != "IMAGE") continue;
            var id = obj.GetProperty("id").GetString();
            if (id is null) continue;
            if (obj.TryGetProperty("image_data", out var data) &&
                data.TryGetProperty("url", out var urlEl) &&
                urlEl.GetString() is string url &&
                url.Length > 0)
            {
                map[id] = url;
            }
        }
    }

    return map;
}

static HttpClient SquareClient(string token)
{
    var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    client.DefaultRequestHeaders.Add("Square-Version", SquareVersion);
    client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    client.DefaultRequestHeaders.UserAgent.ParseAdd("GatheringSonora-SquareCategories/1.0");
    return client;
}

static List<CatalogCategory> ReadCategories(JsonElement root)
{
    var list = new List<CatalogCategory>();
    if (!root.TryGetProperty("objects", out var objects) || objects.ValueKind != JsonValueKind.Array)
    {
        return list;
    }

    foreach (var obj in objects.EnumerateArray())
    {
        if (!obj.TryGetProperty("type", out var type) || type.GetString() != "CATEGORY") continue;
        var id = obj.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
        if (!obj.TryGetProperty("category_data", out var data) || data.ValueKind != JsonValueKind.Object) continue;
        var name = data.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
        bool? top = null;
        if (data.TryGetProperty("is_top_level", out var topEl))
        {
            if (topEl.ValueKind == JsonValueKind.True) top = true;
            else if (topEl.ValueKind == JsonValueKind.False) top = false;
        }

        string? parent = null;
        if (data.TryGetProperty("parent_category", out var parentEl) &&
            parentEl.ValueKind == JsonValueKind.Object &&
            parentEl.TryGetProperty("id", out var parentId))
        {
            parent = parentId.GetString();
        }

        var online = data.TryGetProperty("online_visibility", out var vis) && vis.ValueKind == JsonValueKind.True;
        var categoryType = data.TryGetProperty("category_type", out var ct) ? ct.GetString() : null;
        var images = new List<string>();
        if (data.TryGetProperty("image_ids", out var imageIds) && imageIds.ValueKind == JsonValueKind.Array)
        {
            foreach (var imageId in imageIds.EnumerateArray())
            {
                if (imageId.GetString() is string value && value.Length > 0) images.Add(value);
            }
        }

        var isTop = top == true || (top is null && string.IsNullOrEmpty(parent));
        list.Add(new CatalogCategory(id, name, isTop, online, categoryType, images));
    }

    return list;
}

static bool Keep(CatalogCategory category)
{
    if (!category.TopLevel || !category.Online || category.Name.Length == 0 || category.Id.Length == 0)
    {
        return false;
    }

    if (IsExcludedFromMarketingSite(category.Name))
    {
        return false;
    }

    return category.CategoryType is null || category.CategoryType == "REGULAR_CATEGORY";
}

static bool IsExcludedFromMarketingSite(string name)
{
    var trimmed = name.Trim();
    return trimmed.Equals("Deals", StringComparison.OrdinalIgnoreCase)
        || trimmed.Equals("Clearance Item", StringComparison.OrdinalIgnoreCase)
        || trimmed.Equals("Homestead", StringComparison.OrdinalIgnoreCase)
        || trimmed.Equals("Local", StringComparison.OrdinalIgnoreCase);
}

static string MarketingName(string name)
{
    var trimmed = name.Trim();
    if (trimmed.Equals("Lip Balm", StringComparison.OrdinalIgnoreCase))
    {
        return "Lip Butters";
    }

    return trimmed;
}

static string CategoryUrl(string name, string id) => $"{StoreBase}/shop/{Slug(name)}/{id}";

static string Slug(string name)
{
    var builder = new StringBuilder(name.Length);
    var pendingDash = false;
    foreach (var ch in name.Trim().ToLowerInvariant())
    {
        if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
        {
            if (pendingDash && builder.Length > 0) builder.Append('-');
            pendingDash = false;
            builder.Append(ch);
        }
        else if (ch != '&')
        {
            pendingDash = true;
        }
    }

    return builder.Length == 0 ? "category" : builder.ToString();
}

static string ReplaceJsonLd(string html, IReadOnlyList<SiteCategory> categories)
{
    var start = html.IndexOf(JsonLdStart, StringComparison.Ordinal);
    var end = html.IndexOf(JsonLdEnd, StringComparison.Ordinal);
    if (start < 0 || end < 0 || end < start)
    {
        throw new InvalidOperationException("index.html is missing the category search-listing markers.");
    }

    var items = new StringBuilder();
    for (var i = 0; i < categories.Count; i++)
    {
        var category = categories[i];
        if (i > 0) items.Append(",\n");
        items.Append("      {\n");
        items.Append("        \"@type\": \"ListItem\",\n");
        items.Append("        \"position\": ").Append(i + 1).Append(",\n");
        items.Append("        \"name\": ").Append(JsonString(category.Name)).Append(",\n");
        items.Append("        \"url\": ").Append(JsonString(category.Url)).Append('\n');
        items.Append("      }");
    }

    var block = JsonLdStart + "\n  <script type=\"application/ld+json\">\n  {\n    \"@context\": \"https://schema.org\",\n    \"@type\": \"ItemList\",\n    \"name\": \"Shop categories\",\n    \"itemListElement\": [\n" + items + "\n    ]\n  }\n  </script>\n  " + JsonLdEnd;
    return html[..start] + block + html[(end + JsonLdEnd.Length)..];
}

static string JsonString(string value) => JsonSerializer.Serialize(value);

static string ReplaceGrid(string html, IReadOnlyList<SiteCategory> categories)
{
    var start = html.IndexOf(StartMarker, StringComparison.Ordinal);
    var end = html.IndexOf(EndMarker, StringComparison.Ordinal);
    if (start < 0 || end < 0 || end < start)
    {
        throw new InvalidOperationException("index.html is missing the category markers.");
    }

    var inner = new StringBuilder();
    inner.Append('\n');
    for (var i = 0; i < categories.Count; i++)
    {
        var category = categories[i];
        inner.Append("          <li>\n");
        inner.Append("            <a href=\"").Append(WebUtility.HtmlEncode(category.Url)).Append("\">\n");
        if (!string.IsNullOrEmpty(category.Image))
        {
            inner.Append("              <img src=\"").Append(WebUtility.HtmlEncode(category.Image)).Append('"');
            if (category.Width is int width && category.Height is int height)
            {
                inner.Append(" width=\"").Append(width).Append("\" height=\"").Append(height).Append('"');
            }

            inner.Append(" alt=\"").Append(WebUtility.HtmlEncode(category.Alt)).Append('"');
            if (i == 0) inner.Append(" fetchpriority=\"high\"");
            inner.Append(">\n");
        }

        inner.Append("              <h2>").Append(WebUtility.HtmlEncode(category.Name)).Append("</h2>\n");
        inner.Append("            </a>\n");
        inner.Append("          </li>\n");
    }

    inner.Append("        ");
    var replacement = StartMarker + inner + EndMarker;
    return html[..start] + replacement + html[(end + EndMarker.Length)..];
}

static string UniqueFile(string name, HashSet<string> used)
{
    if (used.Add(name)) return name;
    var stem = Path.GetFileNameWithoutExtension(name);
    var ext = Path.GetExtension(name);
    for (var n = 2; n < 1000; n++)
    {
        var candidate = $"{stem}-{n}{ext}";
        if (used.Add(candidate)) return candidate;
    }

    throw new InvalidOperationException("Could not pick a file name for a category image.");
}

static string Extension(string url, string? mediaType)
{
    var type = mediaType?.Split(';')[0].Trim().ToLowerInvariant();
    switch (type)
    {
        case "image/jpeg": return ".jpg";
        case "image/png": return ".png";
        case "image/webp": return ".webp";
        case "image/gif": return ".gif";
    }

    var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath : url;
    var ext = Path.GetExtension(path).ToLowerInvariant();
    return ext switch
    {
        ".jpeg" => ".jpg",
        ".jpg" or ".png" or ".webp" or ".gif" => ext,
        _ => ".img"
    };
}

static (int Width, int Height)? ImageSize(string path)
{
    var bytes = File.ReadAllBytes(path);
    if (bytes.Length > 24 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
    {
        var width = (bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19];
        var height = (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23];
        return (width, height);
    }

    if (bytes.Length > 4 && bytes[0] == 0xFF && bytes[1] == 0xD8)
    {
        var i = 2;
        while (i + 9 < bytes.Length)
        {
            if (bytes[i] != 0xFF)
            {
                i++;
                continue;
            }

            var marker = bytes[i + 1];
            if (marker is 0xC0 or 0xC1 or 0xC2)
            {
                var height = (bytes[i + 5] << 8) | bytes[i + 6];
                var width = (bytes[i + 7] << 8) | bytes[i + 8];
                return (width, height);
            }

            if (marker is 0xD8 or 0xD9 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                i += 2;
                continue;
            }

            if (i + 3 >= bytes.Length) break;
            var length = (bytes[i + 2] << 8) | bytes[i + 3];
            if (length < 2) break;
            i += 2 + length;
        }
    }

    return null;
}

static string? FindRepoRoot()
{
    var starts = new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory };
    foreach (var start in starts)
    {
        var dir = new DirectoryInfo(start);
        while (dir is not null)
        {
            var index = Path.Combine(dir.FullName, "index.html");
            if (File.Exists(index) && File.ReadAllText(index).Contains(StartMarker, StringComparison.Ordinal))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }
    }

    return null;
}

static string Scrub(string text, string token)
{
    if (token.Length == 0) return text;
    return text.Replace(token, "[token]", StringComparison.Ordinal);
}

static string Trim(string text) => text.Length <= 400 ? text : text[..400];

static int SelfTest()
{
    if (Slug("Salves & Balms") != "salves-balms") return Fail("slug ampersand");
    if (Slug("Soap Accessories") != "soap-accessories") return Fail("slug spaces");
    if (Slug("Soaps") != "soaps") return Fail("slug simple");
    if (MarketingName("Lip Balm") != "Lip Butters") return Fail("lip name");
    if (MarketingName("lip balm") != "Lip Butters") return Fail("lip name case");
    if (MarketingName("Lip Butters") != "Lip Butters") return Fail("lip already renamed");

    const string sample = """
        {"objects":[
          {"type":"CATEGORY","id":"SOAP","category_data":{"name":"Soaps","is_top_level":true,"online_visibility":true,"category_type":"REGULAR_CATEGORY","image_ids":["IMG1"]}},
          {"type":"CATEGORY","id":"CHILD","category_data":{"name":"Body Soaps","is_top_level":false,"online_visibility":true,"parent_category":{"id":"SOAP"}}},
          {"type":"CATEGORY","id":"HIDDEN","category_data":{"name":"Apothecary","is_top_level":true,"online_visibility":false,"category_type":"REGULAR_CATEGORY"}},
          {"type":"CATEGORY","id":"DEALS","category_data":{"name":"Deals","is_top_level":true,"online_visibility":true,"category_type":"REGULAR_CATEGORY"}},
          {"type":"CATEGORY","id":"CLEAR","category_data":{"name":"Clearance Item","is_top_level":true,"online_visibility":true,"category_type":"REGULAR_CATEGORY"}},
          {"type":"CATEGORY","id":"HOME","category_data":{"name":"Homestead","is_top_level":true,"online_visibility":true,"category_type":"REGULAR_CATEGORY"}},
          {"type":"CATEGORY","id":"LOCAL","category_data":{"name":"Local","is_top_level":true,"online_visibility":true,"category_type":"REGULAR_CATEGORY"}},
          {"type":"ITEM","id":"NOPE","item_data":{"name":"Ignore"}}
        ]}
        """;
    using var doc = JsonDocument.Parse(sample);
    var kept = ReadCategories(doc.RootElement).Where(Keep).Select(c => c.Name).ToArray();
    if (kept.Length != 1 || kept[0] != "Soaps") return Fail("filter");

    var html = "<ul>\n        " + StartMarker + "\n        old\n        " + EndMarker + "\n      </ul>";
    var updated = ReplaceGrid(html, new[]
    {
        new SiteCategory
        {
            Id = "SOAP",
            Name = "Soaps & <more>",
            Url = "https://gatheringsonora.square.site/shop/soaps/SOAP",
            Image = "assets/categories/soaps.jpg",
            Alt = "Soaps",
            Width = 10,
            Height = 10
        }
    });
    if (!updated.Contains("Soaps &amp; &lt;more&gt;", StringComparison.Ordinal)) return Fail("encode");
    if (updated.Contains("old", StringComparison.Ordinal)) return Fail("replace");
    if (updated.Contains("fetchpriority=\"high\"", StringComparison.Ordinal) == false) return Fail("priority");
    var withList = "<!-- categories-jsonld:start -->old<!-- categories-jsonld:end -->";
    var listed = ReplaceJsonLd(withList, new[]
    {
        new SiteCategory { Name = "Soaps", Url = "https://gatheringsonora.square.site/shop/soaps/SOAP" }
    });
    if (!listed.Contains("\"name\": \"Soaps\"", StringComparison.Ordinal) || listed.Contains("old", StringComparison.Ordinal)) return Fail("jsonld");

    var secret = "super-secret-token-value";
    if (Scrub("auth " + secret + " end", secret).Contains(secret, StringComparison.Ordinal)) return Fail("scrub");
    Console.WriteLine("self-test ok");
    return 0;
}

static int Fail(string name)
{
    Console.Error.WriteLine("self-test failed: " + name);
    return 1;
}

sealed record CatalogCategory(
    string Id,
    string Name,
    bool TopLevel,
    bool Online,
    string? CategoryType,
    List<string> ImageIds);

sealed record PlannedCategory(string Id, string Name, string Url, string? ImageId, string? Note);

sealed class SiteData
{
    public string Source { get; set; } = "square-catalog";
    public string Store { get; set; } = "https://gatheringsonora.square.site";
    public string? GeneratedAt { get; set; }
    public List<SiteCategory> Categories { get; set; } = new();
}

sealed class SiteCategory
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string? Image { get; set; }
    public string Alt { get; set; } = "";
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? Note { get; set; }
}

sealed record LiveProduct(string ItemId, string ItemName, string ImageId, string ImageUrl);

sealed class TileFile
{
    public string Source { get; set; } = "square-public-products";
    public string Store { get; set; } = "https://gatheringsonora.square.site";
    public string? GeneratedAt { get; set; }
    public List<HomeTile> Tiles { get; set; } = new();
}

sealed class HomeTile
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string CategoryId { get; set; } = "";
    public string? Image { get; set; }
    public string Alt { get; set; } = "";
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? SquareItemId { get; set; }
    public string? SquareImageId { get; set; }
    public string? ItemName { get; set; }
    public string? ImageUrl { get; set; }
    public string? Note { get; set; }
    public bool? Pinned { get; set; }
}
