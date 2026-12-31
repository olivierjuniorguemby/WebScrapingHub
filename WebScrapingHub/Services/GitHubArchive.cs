using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace WebScrapingHub.Services;

public sealed class GitHubArchive : IDisposable
{
    private readonly HttpClient client = new() { Timeout = TimeSpan.FromSeconds(90) };
    private readonly string repoUrl, fileUrl, branch, path;
    public record Snapshot(string Sha, string Json);

    public GitHubArchive(IConfiguration config)
    {
        string Required(string key) => !string.IsNullOrWhiteSpace(config["GitHub:" + key])
            ? config["GitHub:" + key]! : throw new InvalidOperationException("GitHub:" + key + " manquant.");
        var owner = Required("Owner");
        var repo = Required("Repo");
        branch = Required("Branch");
        path = Required("FilePath");
        var token = Required("Token");
        repoUrl = $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}";
        fileUrl = repoUrl + "/contents/" + string.Join("/", path.Split('/').Select(Uri.EscapeDataString));
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WattValue-EEX-Archive");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    private async Task<JsonDocument> GetJson(string url)
    {
        using var response = await client.GetAsync(url);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Lecture GitHub impossible : HTTP {(int)response.StatusCode}. Archive non remplacée.");
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    public async Task<Snapshot> ReadAsync(string? reference = null)
    {
        using var doc = await GetJson(fileUrl + "?ref=" + Uri.EscapeDataString(reference ?? branch));
        var root = doc.RootElement;
        string sha = root.GetProperty("sha").GetString() ?? throw new InvalidDataException("SHA GitHub manquant.");
        if (root.GetProperty("encoding").GetString() == "base64")
        {
            return new(sha, Decode(root.GetProperty("content").GetString()!));
        }
        // Les fichiers cumulatifs peuvent dépasser 1 Mo : lecture du blob exact.
        using var blob = await GetJson(repoUrl + "/git/blobs/" + sha);
        return new(sha, Decode(blob.RootElement.GetProperty("content").GetString()!));
    }

    private static string Decode(string text) => Encoding.UTF8.GetString(Convert.FromBase64String(text));

    public async Task RecoverAsync(PriceArchive archive, EexOptions config, DateOnly today,
        string currentSha, int maxCommits)
    {
        if (maxCommits < 1 || maxCommits > 2000)
            throw new InvalidOperationException("GitHub:MaxHistoryCommits doit être entre 1 et 2000.");
        var seenBlobs = new HashSet<string> { currentSha };
        int visited = 0, added = 0;
        // On lit uniquement le fichier du projet fourni par l'utilisateur.
        // Un commit peut avoir supprimé le fichier : une erreur de lecture
        // interrompt le rattrapage, sans publication partielle.
        for (int page = 1; visited < maxCommits; page++)
        {
            using var commits = await GetJson(repoUrl + "/commits?sha=" + Uri.EscapeDataString(branch)
                + "&path=" + Uri.EscapeDataString(path) + "&per_page=100&page=" + page);
            var list = commits.RootElement;
            if (list.GetArrayLength() == 0) break;
            foreach (var commit in list.EnumerateArray())
            {
                if (visited >= maxCommits) break;
                visited++;
                var snapshot = await ReadAsync(commit.GetProperty("sha").GetString()!);
                if (seenBlobs.Add(snapshot.Sha))
                    added += archive.Merge(PriceArchive.Parse(snapshot.Json)
                        .Where(row => PriceArchive.IsRecoverable(row, config, today)));
                if (visited % 20 == 0) Console.WriteLine($"Historique GitHub : {visited} versions, {added} nouvelles cotations.");
            }
            if (list.GetArrayLength() < 100) break;
        }
        Console.WriteLine($"Historique GitHub : {visited} versions examinées, {added} cotations ajoutées.");
        if (visited == maxCommits)
            Console.WriteLine("⚠️ Limite de versions atteinte : l'historique plus ancien peut rester incomplet.");
    }

    public async Task PublishAsync(string json, Snapshot original)
    {
        // Comparaison sémantique : si rien n'a changé, aucun commit inutile.
        // original archive may be unsorted; first run canonicalizes it if needed.
        if (string.Equals(json, original.Json.TrimStart('\uFEFF'), StringComparison.Ordinal))
        {
            Console.WriteLine("GitHub : archive inchangée, aucun commit.");
            return;
        }
        var payload = new
        {
            message = $"Update EEX archive {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC",
            content = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)),
            branch, sha = original.Sha
        };
        using var body = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await client.PutAsync(fileUrl, body);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Écriture GitHub HTTP {(int)response.StatusCode}. " +
                "Vérifier le jeton et le SHA (conflit éventuel).");
        Console.WriteLine("✅ Archive JSON publiée sur GitHub.");
    }

    public void Dispose() => client.Dispose();
}
