using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

var options = Options.Parse(args);

if (options.ShowHelp)
{
    Options.PrintUsage();
    return 0;
}

if (!File.Exists(options.InputPath))
{
    Console.Error.WriteLine($"Input file not found: {options.InputPath}");
    return 1;
}

Directory.CreateDirectory(options.OutputDirectory);

var parser = new HatenaExportParser();
var posts = parser.Parse(File.ReadAllText(options.InputPath, Encoding.UTF8));
var imageLocalizer = new ImageAssetLocalizer(options.OutputDirectory);
posts = imageLocalizer.LocalizeAsync(posts).GetAwaiter().GetResult();
var writer = new AstroMarkdownWriter(options.OutputDirectory);

var writtenFiles = new List<string>();

foreach (var post in posts)
{
    writtenFiles.Add(writer.Write(post));
}

Console.WriteLine($"Converted {writtenFiles.Count} posts.");
Console.WriteLine($"Output directory: {options.OutputDirectory}");
Console.WriteLine($"Image asset directory: {imageLocalizer.AssetDirectory}");
Console.WriteLine($"Downloaded images: {imageLocalizer.DownloadedCount}");
Console.WriteLine($"Reused images: {imageLocalizer.ReusedCount}");
return 0;

internal sealed record Options(string InputPath, string OutputDirectory, bool ShowHelp)
{
    public static Options Parse(string[] args)
    {
        var defaultInput = Path.Combine(Environment.CurrentDirectory, "hatena", "kidd0320.hatenablog.com.export.txt");
        var defaultOutput = Path.Combine(Environment.CurrentDirectory, "output", "src", "content", "blog");

        var input = defaultInput;
        var output = defaultOutput;
        var showHelp = false;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-h":
                case "--help":
                    showHelp = true;
                    break;
                case "--input":
                    input = RequireValue(args, ref i);
                    break;
                case "--output":
                    output = RequireValue(args, ref i);
                    break;
                default:
                    throw new ArgumentException($"Unknown argument: {args[i]}");
            }
        }

        return new Options(Path.GetFullPath(input), Path.GetFullPath(output), showHelp);
    }

    public static void PrintUsage()
    {
        Console.WriteLine("Hatena export to Astro Markdown converter");
        Console.WriteLine();
        Console.WriteLine("Usage:");
        Console.WriteLine("  dotnet run --project .\\HatenaToAstro.csproj -- --input <export.txt> --output <directory>");
    }

    private static string RequireValue(string[] args, ref int index)
    {
        if (index + 1 >= args.Length)
        {
            throw new ArgumentException($"Missing value for {args[index]}");
        }

        index++;
        return args[index];
    }
}

internal sealed class HatenaExportParser
{
    private static readonly Regex RecordSeparatorRegex = new(@"^\s*--------\s*$", RegexOptions.Multiline | RegexOptions.Compiled);

    public IReadOnlyList<HatenaPost> Parse(string raw)
    {
        var normalized = raw.Replace("\r\n", "\n");
        var records = RecordSeparatorRegex.Split(normalized);
        var posts = new List<HatenaPost>();

        foreach (var record in records)
        {
            if (string.IsNullOrWhiteSpace(record))
            {
                continue;
            }

            var post = ParseRecord(record);
            if (post is not null)
            {
                posts.Add(post);
            }
        }

        return posts;
    }

    private static HatenaPost? ParseRecord(string record)
    {
        var lines = record.Split('\n');
        var metadata = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        var index = 0;
        for (; index < lines.Length; index++)
        {
            var line = lines[index].TrimEnd();
            if (line.Trim() == "-----")
            {
                index++;
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var separatorIndex = line.IndexOf(':');
            if (separatorIndex < 0)
            {
                continue;
            }

            var key = line[..separatorIndex].Trim();
            var value = line[(separatorIndex + 1)..].TrimStart();

            if (!metadata.TryGetValue(key, out var values))
            {
                values = new List<string>();
                metadata[key] = values;
            }

            values.Add(value);
        }

        if (!metadata.ContainsKey("TITLE"))
        {
            return null;
        }

        var body = string.Empty;
        var extendedBody = string.Empty;

        while (index < lines.Length)
        {
            var sectionName = lines[index].TrimEnd();
            index++;

            var contentBuilder = new StringBuilder();
            while (index < lines.Length && lines[index].Trim() != "-----")
            {
                contentBuilder.AppendLine(lines[index]);
                index++;
            }

            if (index < lines.Length && lines[index].Trim() == "-----")
            {
                index++;
            }

            var content = contentBuilder.ToString().TrimEnd('\n');

            if (sectionName.Equals("BODY:", StringComparison.OrdinalIgnoreCase))
            {
                body = content;
            }
            else if (sectionName.Equals("EXTENDED BODY:", StringComparison.OrdinalIgnoreCase))
            {
                extendedBody = content;
            }
        }

        return HatenaPost.From(metadata, body, extendedBody);
    }
}

internal sealed record HatenaPost(
    string Title,
    string Author,
    string Basename,
    string Status,
    DateTimeOffset PublishedAt,
    IReadOnlyList<string> Categories,
    string? Image,
    string MarkdownBody)
{
    public bool IsDraft => !Status.Equals("Publish", StringComparison.OrdinalIgnoreCase);

    public static HatenaPost From(
        IReadOnlyDictionary<string, List<string>> metadata,
        string body,
        string extendedBody)
    {
        static string GetSingle(IReadOnlyDictionary<string, List<string>> source, string key)
            => source.TryGetValue(key, out var values) ? values.FirstOrDefault() ?? string.Empty : string.Empty;

        static IReadOnlyList<string> GetMany(IReadOnlyDictionary<string, List<string>> source, string key)
            => source.TryGetValue(key, out var values) ? values.Where(static value => !string.IsNullOrWhiteSpace(value)).ToArray() : Array.Empty<string>();

        var dateText = GetSingle(metadata, "DATE");
        var published = DateTime.ParseExact(dateText, "MM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture);
        var publishedAt = new DateTimeOffset(published, TimeSpan.FromHours(9));

        var joinedBody = string.Join(
            "\n\n",
            new[] { body, extendedBody }.Where(static section => !string.IsNullOrWhiteSpace(section)));

        var markdownBody = MarkdownConverter.Convert(joinedBody);

        return new HatenaPost(
            Title: GetSingle(metadata, "TITLE"),
            Author: GetSingle(metadata, "AUTHOR"),
            Basename: GetSingle(metadata, "BASENAME"),
            Status: GetSingle(metadata, "STATUS"),
            PublishedAt: publishedAt,
            Categories: GetMany(metadata, "CATEGORY"),
            Image: string.IsNullOrWhiteSpace(GetSingle(metadata, "IMAGE")) ? null : GetSingle(metadata, "IMAGE"),
            MarkdownBody: markdownBody);
    }
}

internal sealed class AstroMarkdownWriter
{
    private readonly string _outputDirectory;

    public AstroMarkdownWriter(string outputDirectory)
    {
        _outputDirectory = outputDirectory;
    }

    public string Write(HatenaPost post)
    {
        Directory.CreateDirectory(_outputDirectory);

        var fileName = BuildFileName(post);
        var path = Path.Combine(_outputDirectory, fileName);

        var content = BuildFrontmatter(post) + "\n" + post.MarkdownBody.Trim() + "\n";
        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        return path;
    }

    private static string BuildFileName(HatenaPost post)
    {
        var stem = Slugify(post.Basename);
        if (string.IsNullOrWhiteSpace(stem))
        {
            stem = post.PublishedAt.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture);
        }

        return $"{stem}.md";
    }

    private static string BuildFrontmatter(HatenaPost post)
    {
        var builder = new StringBuilder();
        builder.AppendLine("---");
        builder.AppendLine($"title: {Yaml(post.Title)}");
        builder.AppendLine($"pubDate: {Yaml(post.PublishedAt.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture))}");
        builder.AppendLine($"draft: {(post.IsDraft ? "true" : "false")}");
        builder.AppendLine($"author: {Yaml(post.Author)}");
        builder.AppendLine($"hatenaBasename: {Yaml(post.Basename)}");
        builder.AppendLine($"hatenaStatus: {Yaml(post.Status)}");

        if (post.Image is not null)
        {
            builder.AppendLine($"image: {Yaml(post.Image)}");
        }

        if (post.Categories.Count > 0)
        {
            builder.AppendLine("categories:");
            foreach (var category in post.Categories)
            {
                builder.AppendLine($"  - {Yaml(category)}");
            }
        }

        builder.AppendLine("---");
        return builder.ToString().TrimEnd();
    }

    private static string Slugify(string value)
    {
        var slug = value.Replace('/', '-').Replace('\\', '-');
        slug = Regex.Replace(slug, @"[^\p{L}\p{Nd}\-_]+", "-", RegexOptions.CultureInvariant);
        slug = Regex.Replace(slug, "-{2,}", "-", RegexOptions.CultureInvariant);
        return slug.Trim('-');
    }

    private static string Yaml(string value)
        => $"'{value.Replace("'", "''")}'";
}

internal sealed class ImageAssetLocalizer
{
    private static readonly Regex MarkdownImageRegex = new(@"!\[(?<alt>[^\]]*)\]\((?<url>https?://[^)\s]+)\)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _assetDirectory;
    private readonly HttpClient _httpClient = new();
    private readonly Dictionary<string, string> _urlToAssetPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _fileNameToUrl = new(StringComparer.OrdinalIgnoreCase);

    public ImageAssetLocalizer(string outputDirectory)
    {
        _assetDirectory = Path.GetFullPath(Path.Combine(outputDirectory, "..", "..", "assets", "images"));
        Directory.CreateDirectory(_assetDirectory);
    }

    public string AssetDirectory => _assetDirectory;

    public int DownloadedCount { get; private set; }

    public int ReusedCount { get; private set; }

    public async Task<IReadOnlyList<HatenaPost>> LocalizeAsync(IReadOnlyList<HatenaPost> posts)
    {
        var localizedPosts = new List<HatenaPost>(posts.Count);
        var postDirectory = Path.GetFullPath(Path.Combine(_assetDirectory, "..", "..", "content", "blog"));

        foreach (var post in posts)
        {
            var markdownBody = await ReplaceMarkdownImageUrlsAsync(post.MarkdownBody, postDirectory);
            var eyecatchImage = await LocalizeUrlIfNeededAsync(post.Image, postDirectory);

            localizedPosts.Add(post with
            {
                Image = eyecatchImage,
                MarkdownBody = markdownBody,
            });
        }

        return localizedPosts;
    }

    private async Task<string> ReplaceMarkdownImageUrlsAsync(string markdown, string postDirectory)
    {
        var builder = new StringBuilder();
        var lastIndex = 0;

        foreach (Match match in MarkdownImageRegex.Matches(markdown))
        {
            builder.Append(markdown, lastIndex, match.Index - lastIndex);

            var original = match.Value;
            var imageUrl = match.Groups["url"].Value;
            var localizedUrl = await LocalizeUrlIfNeededAsync(imageUrl, postDirectory);

            if (!string.Equals(imageUrl, localizedUrl, StringComparison.Ordinal))
            {
                original = original.Replace(imageUrl, localizedUrl, StringComparison.Ordinal);
            }

            builder.Append(original);
            lastIndex = match.Index + match.Length;
        }

        builder.Append(markdown, lastIndex, markdown.Length - lastIndex);
        return builder.ToString();
    }

    private async Task<string> LocalizeUrlIfNeededAsync(string? value, string postDirectory)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return value ?? string.Empty;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !IsHatenaImageUrl(uri))
        {
            return value;
        }

        var assetPath = await EnsureDownloadedAsync(uri);
        var relativePath = Path.GetRelativePath(postDirectory, assetPath).Replace('\\', '/');
        return relativePath;
    }

    private async Task<string> EnsureDownloadedAsync(Uri uri)
    {
        var url = uri.AbsoluteUri;

        if (_urlToAssetPath.TryGetValue(url, out var cachedPath))
        {
            ReusedCount++;
            return cachedPath;
        }

        var fileName = BuildAssetFileName(uri);
        var assetPath = Path.Combine(_assetDirectory, fileName);

        if (File.Exists(assetPath))
        {
            _urlToAssetPath[url] = assetPath;
            ReusedCount++;
            return assetPath;
        }

        using var response = await _httpClient.GetAsync(uri);
        response.EnsureSuccessStatusCode();

        await using var sourceStream = await response.Content.ReadAsStreamAsync();
        await using var fileStream = File.Create(assetPath);
        await sourceStream.CopyToAsync(fileStream);

        _urlToAssetPath[url] = assetPath;
        DownloadedCount++;
        return assetPath;
    }

    private string BuildAssetFileName(Uri uri)
    {
        var rawName = Path.GetFileName(uri.LocalPath);
        var safeName = SanitizeFileName(rawName);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = "image";
        }

        var extension = Path.GetExtension(safeName);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = ".img";
            safeName += extension;
        }

        if (!_fileNameToUrl.TryGetValue(safeName, out var existingUrl) || existingUrl.Equals(uri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
        {
            _fileNameToUrl[safeName] = uri.AbsoluteUri;
            return safeName;
        }

        var nameWithoutExtension = Path.GetFileNameWithoutExtension(safeName);
        var hashSuffix = ComputeShortHash(uri.AbsoluteUri);
        var uniqueName = $"{nameWithoutExtension}-{hashSuffix}{extension}";
        _fileNameToUrl[uniqueName] = uri.AbsoluteUri;
        return uniqueName;
    }

    private static bool IsHatenaImageUrl(Uri uri)
    {
        var host = uri.Host.ToLowerInvariant();
        return host.Contains("hatena") || host.Contains("st-hatena");
    }

    private static string SanitizeFileName(string fileName)
    {
        var sanitized = WebUtility.UrlDecode(fileName);
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            sanitized = sanitized.Replace(invalid, '-');
        }

        sanitized = sanitized.Replace(' ', '-');
        return sanitized;
    }

    private static string ComputeShortHash(string value)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(bytes[..4]).ToLowerInvariant();
    }
}

internal static class MarkdownConverter
{
    private static readonly Regex ScriptRegex = new(@"<script\b.*?</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex RawHatenaLinkRegex = new(@"\[(https?://[^\]:]+):title\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex RawCodeBlockRegex = new(@">(?<lang>\w+)>\|\s*<br\s*/?>\s*(?<code>.*?)\s*</p>\s*<table>\s*<tr>\s*<td><<</td>\s*</tr>\s*</table>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex BrokenFootnoteMarkdownRegex = new(@"\[\^[0-9]+\][^\r\n]*?\*(\d+)", RegexOptions.Compiled);
    private static readonly Regex FootnoteWhitespaceRegex = new(@"\[\^(\d+)\]\s*\n+\s*([)\]】》」』）〕])", RegexOptions.Compiled);
    private static readonly Regex YoutubeEmbedMarkdownRegex = new(@"https://www\.youtube(?:-nocookie)?\.com/embed/([A-Za-z0-9_-]+)(?:\?[^\)\s]+)?", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TagRegex = new(@"<!--.*?-->|<[^>]+>", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex AttributeRegex = new(@"([a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s""'>/]+))", RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase) { "br", "img" };
    private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "div", "p", "pre", "blockquote", "table", "tr", "td", "th", "ul", "ol", "li",
        "h1", "h2", "h3", "h4", "h5", "h6", "iframe", "center", "tbody", "cite"
    };

    public static string Convert(string html)
    {
        var normalized = NormalizeHtml(html);
        var root = ParseFragment(normalized);
        var markdown = RenderBlockNodes(root.Children).Trim();
        markdown = BrokenFootnoteMarkdownRegex.Replace(markdown, "[^$1]");
        markdown = FootnoteWhitespaceRegex.Replace(markdown, "[^$1]$2");
        markdown = YoutubeEmbedMarkdownRegex.Replace(markdown, "https://www.youtube.com/watch?v=$1");
        markdown = Regex.Replace(markdown, @"\n{3,}", "\n\n");
        return markdown;
    }

    private static string NormalizeHtml(string html)
    {
        var normalized = html.Replace("\r\n", "\n");
        normalized = ScriptRegex.Replace(normalized, string.Empty);
        normalized = RawHatenaLinkRegex.Replace(normalized, static match => $"<a href=\"{match.Groups[1].Value}\">{match.Groups[1].Value}</a>");
        normalized = RawCodeBlockRegex.Replace(normalized, static match =>
        {
            var lang = new string(match.Groups["lang"].Value.Reverse().ToArray()).ToLowerInvariant();
            var code = match.Groups["code"].Value.Trim();
            return $"<pre class=\"code lang-{lang}\" data-lang=\"{lang}\">{code}</pre>";
        });
        return normalized;
    }

    private static ElementNode ParseFragment(string html)
    {
        var root = new ElementNode("root", new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        var stack = new Stack<ElementNode>();
        stack.Push(root);

        var cursor = 0;
        foreach (Match match in TagRegex.Matches(html))
        {
            if (match.Index > cursor)
            {
                stack.Peek().Children.Add(new TextNode(html[cursor..match.Index]));
            }

            var tag = match.Value;
            cursor = match.Index + match.Length;

            if (tag.StartsWith("<!--", StringComparison.Ordinal))
            {
                continue;
            }

            ProcessTag(tag, stack);
        }

        if (cursor < html.Length)
        {
            stack.Peek().Children.Add(new TextNode(html[cursor..]));
        }

        return root;
    }

    private static void ProcessTag(string rawTag, Stack<ElementNode> stack)
    {
        var tagBody = rawTag[1..^1].Trim();
        if (tagBody.Length == 0)
        {
            return;
        }

        if (tagBody[0] == '/')
        {
            var endName = tagBody[1..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
            CloseTag(stack, endName);
            return;
        }

        var selfClosing = tagBody.EndsWith("/", StringComparison.Ordinal);
        if (selfClosing)
        {
            tagBody = tagBody[..^1].TrimEnd();
        }

        var nameEnd = tagBody.IndexOfAny(new[] { ' ', '\t', '\n', '\r' });
        var tagName = (nameEnd >= 0 ? tagBody[..nameEnd] : tagBody).ToLowerInvariant();
        var attributeText = nameEnd >= 0 ? tagBody[nameEnd..] : string.Empty;

        AutoClose(stack, tagName);

        var element = new ElementNode(tagName, ParseAttributes(attributeText));
        stack.Peek().Children.Add(element);

        if (!selfClosing && !VoidTags.Contains(tagName))
        {
            stack.Push(element);
        }
    }

    private static Dictionary<string, string> ParseAttributes(string text)
    {
        var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AttributeRegex.Matches(text))
        {
            var value = match.Groups[2].Success
                ? match.Groups[2].Value
                : match.Groups[3].Success
                    ? match.Groups[3].Value
                    : match.Groups[4].Value;

            attributes[match.Groups[1].Value] = WebUtility.HtmlDecode(value);
        }

        return attributes;
    }

    private static void AutoClose(Stack<ElementNode> stack, string nextTag)
    {
        while (stack.Count > 1)
        {
            var current = stack.Peek().Name;

            if (current.Equals("p", StringComparison.OrdinalIgnoreCase) && BlockTags.Contains(nextTag))
            {
                stack.Pop();
                continue;
            }

            if (current.Equals("li", StringComparison.OrdinalIgnoreCase) && nextTag.Equals("li", StringComparison.OrdinalIgnoreCase))
            {
                stack.Pop();
                continue;
            }

            if (current.Equals("tr", StringComparison.OrdinalIgnoreCase) && nextTag.Equals("tr", StringComparison.OrdinalIgnoreCase))
            {
                stack.Pop();
                continue;
            }

            if ((current.Equals("td", StringComparison.OrdinalIgnoreCase) || current.Equals("th", StringComparison.OrdinalIgnoreCase))
                && (nextTag.Equals("td", StringComparison.OrdinalIgnoreCase) || nextTag.Equals("th", StringComparison.OrdinalIgnoreCase)))
            {
                stack.Pop();
                continue;
            }

            break;
        }
    }

    private static void CloseTag(Stack<ElementNode> stack, string tagName)
    {
        while (stack.Count > 1)
        {
            var current = stack.Pop();
            if (current.Name.Equals(tagName, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
    }

    private static string RenderBlockNodes(IEnumerable<HtmlNode> nodes)
    {
        var builder = new StringBuilder();
        var inlineBuffer = new List<HtmlNode>();

        void FlushInlineBuffer()
        {
            if (inlineBuffer.Count == 0)
            {
                return;
            }

            var inline = RenderInlineNodes(inlineBuffer).Trim();
            inlineBuffer.Clear();

            if (!string.IsNullOrWhiteSpace(inline))
            {
                builder.AppendLine(inline);
                builder.AppendLine();
            }
        }

        foreach (var node in nodes)
        {
            if (IsBlockNode(node))
            {
                FlushInlineBuffer();
                var rendered = RenderBlockNode((ElementNode)node).TrimEnd();
                if (!string.IsNullOrWhiteSpace(rendered))
                {
                    builder.AppendLine(rendered);
                    builder.AppendLine();
                }
            }
            else
            {
                inlineBuffer.Add(node);
            }
        }

        FlushInlineBuffer();
        return builder.ToString();
    }

    private static bool IsBlockNode(HtmlNode node)
        => node is ElementNode element && BlockTags.Contains(element.Name);

    private static string RenderBlockNode(ElementNode element)
    {
        return element.Name switch
        {
            "p" => RenderParagraph(element),
            "div" => RenderDiv(element),
            "h1" => RenderHeading(element, 1),
            "h2" => RenderHeading(element, 2),
            "h3" => RenderHeading(element, 3),
            "h4" => RenderHeading(element, 4),
            "h5" => RenderHeading(element, 5),
            "h6" => RenderHeading(element, 6),
            "ul" => RenderList(element, ordered: false, depth: 0),
            "ol" => RenderList(element, ordered: true, depth: 0),
            "blockquote" => RenderBlockquote(element),
            "pre" => RenderPre(element),
            "table" => RenderTable(element),
            "iframe" => RenderIframe(element),
            "center" => RenderBlockNodes(element.Children),
            "cite" => HasClass(element, "hatena-citation") ? string.Empty : RenderParagraphLike(element.Children),
            "tbody" => RenderBlockNodes(element.Children),
            _ => RenderBlockNodes(element.Children),
        };
    }

    private static string RenderParagraph(ElementNode element)
        => RenderParagraphLike(element.Children);

    private static string RenderParagraphLike(IEnumerable<HtmlNode> children)
        => RenderInlineNodes(children).Trim();

    private static string RenderDiv(ElementNode element)
    {
        if (HasClass(element, "section"))
        {
            return RenderBlockNodes(element.Children);
        }

        if (HasClass(element, "hatena-asin-detail"))
        {
            return RenderAsinDetail(element);
        }

        if (HasClass(element, "footnote"))
        {
            return RenderFootnoteBlock(element);
        }

        if (HasClass(element, "embed-group"))
        {
            return string.Empty;
        }

        return RenderBlockNodes(element.Children);
    }

    private static string RenderHeading(ElementNode element, int level)
    {
        var text = RenderInlineNodes(element.Children).Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return $"{new string('#', level)} {text}";
    }

    private static string RenderList(ElementNode list, bool ordered, int depth)
    {
        var builder = new StringBuilder();
        var itemIndex = 1;

        foreach (var child in list.Children.OfType<ElementNode>().Where(static element => element.Name is "li"))
        {
            var marker = ordered ? $"{itemIndex}. " : "- ";
            var indent = new string(' ', depth * 2);
            var inlineParts = new List<HtmlNode>();
            var nestedParts = new List<string>();

            foreach (var node in child.Children)
            {
                if (node is ElementNode nested && nested.Name is "ul" or "ol")
                {
                    var nestedMarkdown = RenderList(nested, nested.Name == "ol", depth + 1).TrimEnd();
                    if (!string.IsNullOrWhiteSpace(nestedMarkdown))
                    {
                        nestedParts.Add(nestedMarkdown);
                    }
                }
                else if (node is ElementNode block && IsBlockNode(block) && block.Name is not "br")
                {
                    var blockText = RenderBlockNode(block).Trim();
                    if (!string.IsNullOrWhiteSpace(blockText))
                    {
                        nestedParts.Add(IndentLines(blockText, 2));
                    }
                }
                else
                {
                    inlineParts.Add(node);
                }
            }

            var content = RenderInlineNodes(inlineParts).Trim();
            builder.Append(indent).Append(marker).AppendLine(content);

            foreach (var nestedPart in nestedParts)
            {
                builder.AppendLine(IndentLines(nestedPart, 2));
            }

            itemIndex++;
        }

        return builder.ToString().TrimEnd();
    }

    private static string RenderBlockquote(ElementNode element)
    {
        var content = RenderBlockNodes(element.Children).Trim();
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var lines = content.Split('\n');
        var builder = new StringBuilder();
        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                builder.AppendLine(">");
            }
            else
            {
                builder.Append("> ").AppendLine(line);
            }
        }

        return builder.ToString().TrimEnd();
    }

    private static string RenderPre(ElementNode element)
    {
        var language = ExtractLanguage(element);
        var code = ExtractPlainText(element, preserveWhitespace: true).Trim('\n');
        if (string.IsNullOrWhiteSpace(code))
        {
            return string.Empty;
        }

        var fence = code.Contains("```", StringComparison.Ordinal) ? "````" : "```";
        return $"{fence}{language}\n{code}\n{fence}";
    }

    private static string RenderTable(ElementNode table)
    {
        var rows = GetRows(table).ToList();
        if (rows.Count == 0)
        {
            return string.Empty;
        }

        var cells = rows
            .Select(static row => row.Children
                .OfType<ElementNode>()
                .Where(static cell => cell.Name is "td" or "th")
                .Select(static cell => EscapeTableCell(RenderInlineNodes(cell.Children).Trim()))
                .ToList())
            .Where(static row => row.Count > 0)
            .ToList();

        if (cells.Count == 0)
        {
            return string.Empty;
        }

        if (cells.Count == 1 && cells[0].Count == 1)
        {
            return cells[0][0];
        }

        var columnCount = cells.Max(static row => row.Count);
        foreach (var row in cells)
        {
            while (row.Count < columnCount)
            {
                row.Add(string.Empty);
            }
        }

        var header = cells[0];
        var builder = new StringBuilder();
        builder.AppendLine($"| {string.Join(" | ", header)} |");
        builder.AppendLine($"| {string.Join(" | ", Enumerable.Repeat("---", columnCount))} |");

        foreach (var row in cells.Skip(1))
        {
            builder.AppendLine($"| {string.Join(" | ", row)} |");
        }

        return builder.ToString().TrimEnd();
    }

    private static IEnumerable<ElementNode> GetRows(ElementNode table)
    {
        foreach (var child in table.Children.OfType<ElementNode>())
        {
            if (child.Name == "tr")
            {
                yield return child;
            }
            else if (child.Name == "tbody")
            {
                foreach (var row in GetRows(child))
                {
                    yield return row;
                }
            }
        }
    }

    private static string RenderIframe(ElementNode element)
    {
        var source = element.GetAttribute("src");
        var title = element.GetAttribute("title");
        if (string.IsNullOrWhiteSpace(source))
        {
            return string.Empty;
        }

        var link = ExtractEmbedUrl(source) ?? source;
        var label = string.IsNullOrWhiteSpace(title) ? link : title;
        return $"[{label}]({link})";
    }

    private static string RenderAsinDetail(ElementNode element)
    {
        var titleLink = FindFirstDescendant(element, static candidate => HasClass(candidate, "hatena-asin-detail-title"))
            ?.Children.OfType<ElementNode>()
            .FirstOrDefault(static child => child.Name == "a");

        var image = FindFirstDescendant(element, static candidate => candidate.Name == "img");
        var fallbackLink = FindFirstDescendant(element, static candidate => candidate.Name == "a" && candidate.GetAttribute("href") is not null);
        var productLink = titleLink?.GetAttribute("href") ?? fallbackLink?.GetAttribute("href");
        var title = titleLink is not null ? RenderInlineNodes(titleLink.Children).Trim() : image?.GetAttribute("alt") ?? productLink ?? "Amazon";
        var imageUrl = image?.GetAttribute("src");

        var builder = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(imageUrl) && !string.IsNullOrWhiteSpace(productLink))
        {
            builder.AppendLine($"[![{EscapeBracketText(title)}]({imageUrl})]({productLink})");
        }

        if (!string.IsNullOrWhiteSpace(productLink))
        {
            builder.AppendLine($"[{title}]({productLink})");
        }
        else if (!string.IsNullOrWhiteSpace(title))
        {
            builder.AppendLine(title);
        }

        return builder.ToString().TrimEnd();
    }

    private static string RenderFootnoteBlock(ElementNode element)
    {
        var notes = element.Children
            .OfType<ElementNode>()
            .Where(static child => child.Name == "p")
            .Select(RenderSingleFootnote)
            .Where(static text => !string.IsNullOrWhiteSpace(text))
            .ToList();

        return string.Join("\n", notes);
    }

    private static string RenderSingleFootnote(ElementNode noteParagraph)
    {
        var numberLink = FindFirstDescendant(noteParagraph, static candidate => HasClass(candidate, "footnote-number"));
        var footnoteText = FindFirstDescendant(noteParagraph, static candidate => HasClass(candidate, "footnote-text"));
        var number = ExtractFootnoteNumber(numberLink is null ? string.Empty : RenderInlineNodes(numberLink.Children));
        var text = footnoteText is null ? string.Empty : RenderInlineNodes(footnoteText.Children).Trim();

        if (string.IsNullOrWhiteSpace(number) || string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return $"[^{number}]: {text}";
    }

    private static string RenderInlineNodes(IEnumerable<HtmlNode> nodes)
    {
        var builder = new StringBuilder();
        foreach (var node in nodes)
        {
            builder.Append(RenderInlineNode(node));
        }

        var text = builder.ToString();
        text = Regex.Replace(text, @"[ \t]{2,}", " ");
        text = Regex.Replace(text, @" *\n *", "\n");
        return text;
    }

    private static string RenderInlineNode(HtmlNode node)
    {
        if (node is TextNode textNode)
        {
            return NormalizeInlineText(textNode.Text);
        }

        var element = (ElementNode)node;
        return element.Name switch
        {
            "br" => "  \n",
            "a" => RenderLink(element),
            "img" => RenderImage(element),
            "strong" => WrapInline("**", element.Children),
            "b" => WrapInline("**", element.Children),
            "em" => WrapInline("*", element.Children),
            "i" => WrapInline("*", element.Children),
            "s" => WrapInline("~~", element.Children),
            "span" => RenderInlineNodes(element.Children),
            "cite" => RenderInlineNodes(element.Children),
            _ when BlockTags.Contains(element.Name) => RenderBlockNode(element),
            _ => RenderInlineNodes(element.Children),
        };
    }

    private static string RenderLink(ElementNode element)
    {
        var href = NormalizeSpecialUrl(element.GetAttribute("href"));
        var text = RenderInlineNodes(element.Children).Trim();

        if (HasClass(element, "keyword"))
        {
            return text;
        }

        if (!string.IsNullOrWhiteSpace(href) && href.StartsWith("#", StringComparison.Ordinal))
        {
            var number = ExtractFootnoteNumber(text);
            return string.IsNullOrWhiteSpace(number) ? text : $"[^{number}]";
        }

        if (string.IsNullOrWhiteSpace(href))
        {
            return text;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return $"<{href}>";
        }

        if (text.StartsWith("![", StringComparison.Ordinal))
        {
            return $"[{text}]({href})";
        }

        if (text.Equals(href, StringComparison.Ordinal))
        {
            return $"<{href}>";
        }

        return $"[{text}]({href})";
    }

    private static string RenderImage(ElementNode element)
    {
        var source = element.GetAttribute("src");
        if (string.IsNullOrWhiteSpace(source))
        {
            return string.Empty;
        }

        var alt = element.GetAttribute("alt");
        var title = element.GetAttribute("title");
        var label = string.IsNullOrWhiteSpace(alt)
            ? string.IsNullOrWhiteSpace(title) ? "image" : title
            : alt;

        return $"![{EscapeBracketText(label)}]({source})";
    }

    private static string WrapInline(string marker, IEnumerable<HtmlNode> children)
    {
        var content = RenderInlineNodes(children).Trim();
        return string.IsNullOrWhiteSpace(content) ? string.Empty : $"{marker}{content}{marker}";
    }

    private static string NormalizeInlineText(string value)
    {
        var text = WebUtility.HtmlDecode(value)
            .Replace('\u00A0', ' ')
            .Replace("\r", string.Empty)
            .Replace("\n", " ");

        text = Regex.Replace(text, @"\s+", " ");
        return text;
    }

    private static string ExtractPlainText(HtmlNode node, bool preserveWhitespace)
    {
        return node switch
        {
            TextNode textNode => preserveWhitespace
                ? WebUtility.HtmlDecode(textNode.Text).Replace("\r", string.Empty)
                : NormalizeInlineText(textNode.Text),
            ElementNode element when element.Name == "br" => "\n",
            ElementNode element => string.Concat(element.Children.Select(child => ExtractPlainText(child, preserveWhitespace))),
            _ => string.Empty,
        };
    }

    private static string ExtractLanguage(ElementNode element)
    {
        var dataLang = element.GetAttribute("data-lang");
        if (!string.IsNullOrWhiteSpace(dataLang))
        {
            return dataLang;
        }

        var className = element.GetAttribute("class") ?? string.Empty;
        var match = Regex.Match(className, @"\blang-([A-Za-z0-9#+-]+)\b");
        return match.Success ? match.Groups[1].Value : string.Empty;
    }

    private static string? ExtractEmbedUrl(string source)
    {
        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri))
        {
            return source;
        }

        var query = uri.Query.TrimStart('?');
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var segments = pair.Split('=', 2);
            if (segments.Length == 2 && segments[0].Equals("url", StringComparison.OrdinalIgnoreCase))
            {
                return NormalizeSpecialUrl(WebUtility.UrlDecode(segments[1]));
            }
        }

        return NormalizeSpecialUrl(source);
    }

    private static string? NormalizeSpecialUrl(string? source)
    {
        if (string.IsNullOrWhiteSpace(source))
        {
            return source;
        }

        if (!Uri.TryCreate(source, UriKind.Absolute, out var uri))
        {
            return source;
        }

        if ((uri.Host.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Contains("youtube-nocookie.com", StringComparison.OrdinalIgnoreCase))
            && uri.AbsolutePath.StartsWith("/embed/", StringComparison.OrdinalIgnoreCase))
        {
            var videoId = uri.AbsolutePath["/embed/".Length..];
            return $"https://www.youtube.com/watch?v={videoId}";
        }

        return source;
    }

    private static ElementNode? FindFirstDescendant(ElementNode root, Func<ElementNode, bool> predicate)
    {
        foreach (var child in root.Children.OfType<ElementNode>())
        {
            if (predicate(child))
            {
                return child;
            }

            var nested = FindFirstDescendant(child, predicate);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
    }

    private static bool HasClass(ElementNode element, string className)
    {
        var classes = element.GetAttribute("class");
        if (string.IsNullOrWhiteSpace(classes))
        {
            return false;
        }

        return classes.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(part => part.Equals(className, StringComparison.OrdinalIgnoreCase));
    }

    private static string EscapeTableCell(string value)
        => value.Replace("|", "\\|", StringComparison.Ordinal).Replace("\n", "<br />", StringComparison.Ordinal);

    private static string EscapeBracketText(string value)
        => value.Replace("[", "\\[", StringComparison.Ordinal).Replace("]", "\\]", StringComparison.Ordinal);

    private static string ExtractFootnoteNumber(string value)
    {
        var match = Regex.Match(value, @"(\d+)");
        return match.Success ? match.Groups[1].Value : string.Empty;
    }

    private static string IndentLines(string value, int spaces)
    {
        var indent = new string(' ', spaces);
        return string.Join(
            "\n",
            value.Split('\n').Select(line => line.Length == 0 ? line : indent + line));
    }
}

internal abstract class HtmlNode;

internal sealed class TextNode : HtmlNode
{
    public TextNode(string text)
    {
        Text = text;
    }

    public string Text { get; }
}

internal sealed class ElementNode : HtmlNode
{
    public ElementNode(string name, Dictionary<string, string> attributes)
    {
        Name = name;
        Attributes = attributes;
    }

    public string Name { get; }

    public Dictionary<string, string> Attributes { get; }

    public List<HtmlNode> Children { get; } = new();

    public string? GetAttribute(string name)
        => Attributes.TryGetValue(name, out var value) ? value : null;
}
