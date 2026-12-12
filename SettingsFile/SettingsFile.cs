using System.Collections.Concurrent;
using System.Globalization;

public interface ISettingsEncryptor
{
    string Encrypt(string Value);
    string Decrypt(string Value);
}

public sealed class SettingsFile : IDisposable
{
    private readonly ConcurrentQueue<(string Category, string Setting, string Value, bool IsRemove, bool IsCategoryRemove)> WriteQueue = new();
    private readonly SemaphoreSlim FileSemaphore = new(1, 1);
    private readonly CancellationTokenSource Cts = new();
    private Dictionary<string, Dictionary<string, string>> Categories = new();
    private readonly string FilePath;
    private readonly ISettingsEncryptor? Encryptor;
    private readonly Action<string, Exception?> Log;
    private readonly Task WorkerTask;
    public SettingsFile(string Path, ISettingsEncryptor? EncryptionProvider = null, Action<string, Exception?>? Log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Path);
        FilePath = System.IO.Path.GetFullPath(Path);
        Encryptor = EncryptionProvider;
        this.Log = Log ?? ((message, exception) => Console.Error.WriteLine($"{message} {exception}"));
        try
        {
            if (File.Exists(FilePath)) Categories = Parse(Decode(File.ReadAllText(FilePath)));
        }
        catch (Exception ex)
        {
            this.Log($"Could not load settings from {FilePath}.", ex);
            throw;
        }
        WorkerTask = Task.Run(ProcessQueueAsync);
    }

    public async Task<bool> ReloadAsync()
    {
        await FlushAsync();
        await FileSemaphore.WaitAsync();
        try
        {
            Categories = Parse(Decode(await File.ReadAllTextAsync(FilePath)));
            return true;
        }
        catch (Exception ex)
        {
            Log($"Reload of {FilePath} failed, keeping current settings.", ex);
            return false;
        }
        finally { FileSemaphore.Release(); }
    }

    public string Get(string Category, string Setting, string DefaultValue = "") => TryGetRaw(Category, Setting, out string value) ? value : DefaultValue;
    public T Get<T>(string Category, string Setting, T DefaultValue) => TryGet(Category, Setting, out T value) ? value : DefaultValue;
    public bool TryGet<T>(string Category, string Setting, out T Value)
    {
        Value = default!;
        if (!TryGetRaw(Category, Setting, out string raw) || raw.Length == 0) return false;
        Type type = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
        try
        {
            Value = (T)(type == typeof(TimeSpan) ? TimeSpan.Parse(raw, CultureInfo.InvariantCulture) : type.IsEnum ? Enum.Parse(type, raw, true) : Convert.ChangeType(raw, type, CultureInfo.InvariantCulture));
            return true;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException or ArgumentException)
        {
            Log($"Setting [{Category}] {Setting} is not a valid {type.Name}.", ex);
            return false;
        }
    }

    public void Set(string Category, string Setting, string Value) => WriteQueue.Enqueue((CheckCategory(Category), CheckSetting(Setting), CheckLine(Value), false, false));
    public void Set<T>(string Category, string Setting, T Value) => Set(Category, Setting, Convert.ToString(Value, CultureInfo.InvariantCulture) ?? "");
    public bool RemoveSetting(string Category, string Setting)
    {
        WriteQueue.Enqueue((CheckCategory(Category), CheckSetting(Setting), "", true, false));
        return true;
    }

    public bool RemoveCategory(string Category)
    {
        WriteQueue.Enqueue((CheckCategory(Category), "", "", false, true));
        return true;
    }

    public IEnumerable<string> GetCategories()
    {
        FileSemaphore.Wait();
        try { return new List<string>(Categories.Keys); }
        finally { FileSemaphore.Release(); }
    }

    public IEnumerable<string> GetSettings(string Category)
    {
        FileSemaphore.Wait();
        try { return Categories.TryGetValue(Category, out Dictionary<string, string>? dict) ? new List<string>(dict.Keys) : []; }
        finally { FileSemaphore.Release(); }
    }

    public Task SetAsync(string Category, string Setting, string Value) { Set(Category, Setting, Value); return Task.CompletedTask; }
    public Task SetAsync<T>(string Category, string Setting, T Value) { Set(Category, Setting, Value); return Task.CompletedTask; }
    public Task RemoveSettingAsync(string Category, string Setting) { RemoveSetting(Category, Setting); return Task.CompletedTask; }
    public Task RemoveCategoryAsync(string Category) { RemoveCategory(Category); return Task.CompletedTask; }
    public async Task FlushAsync()
    {
        while (!WriteQueue.IsEmpty) await Task.Delay(5);
        await FileSemaphore.WaitAsync();
        FileSemaphore.Release();
    }

    public void Flush()
    {
        while (!WriteQueue.IsEmpty) Thread.Sleep(5);
        FileSemaphore.Wait();
        FileSemaphore.Release();
    }

    public void Dispose()
    {
        Cts.Cancel();
        WorkerTask.Wait();
        FileSemaphore.Dispose();
        Cts.Dispose();
    }

    private bool TryGetRaw(string Category, string Setting, out string Value)
    {
        FileSemaphore.Wait();
        try
        {
            Value = "";
            if (!Categories.TryGetValue(Category, out Dictionary<string, string>? dict) || !dict.TryGetValue(Setting, out string? found)) return false;
            Value = found;
            return true;
        }
        finally { FileSemaphore.Release(); }
    }

    private static string CheckLine(string Text) => Text is not null && Text.IndexOfAny(['\r', '\n']) < 0 ? Text.Trim() : throw new ArgumentException("Text cannot be null or contain line breaks.");
    private static string CheckCategory(string Category) => CheckLine(Category);
    private static string CheckSetting(string Setting) => CheckLine(Setting) is { Length: > 0 } name && !name.Contains(':') && name[0] is not ('[' or '#' or ';') ? name : throw new ArgumentException($"Invalid setting name '{Setting}'.");
    private string Decode(string Content) => Encryptor is null ? Content : Encryptor.Decrypt(Content);
    private static Dictionary<string, Dictionary<string, string>> Parse(string Data)
    {
        Dictionary<string, Dictionary<string, string>> result = new();
        string category = "";
        string[] lines = Data.Split(["\r\n", "\n"], StringSplitOptions.None);
        for (int number = 0; number < lines.Length; number++)
        {
            string line = lines[number].Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            bool isHeader = line[0] == '[' && line[^1] == ']';
            int idx = line.IndexOf(':');
            if (!isHeader && idx < 1) throw new InvalidDataException($"Invalid settings line {number + 1}.");
            if (isHeader) category = line[1..^1].Trim();
            if (!result.TryGetValue(category, out Dictionary<string, string>? dict)) result[category] = dict = new();
            if (!isHeader) dict[line[..idx].Trim()] = line[(idx + 1)..].Trim();
        }
        return result;
    }

    private string Serialize() => string.Join(Environment.NewLine, Categories.SelectMany(cat => cat.Value.Select(kv => $"{kv.Key}: {kv.Value}").Prepend($"[{cat.Key}]").Append("")));
    private async Task ProcessQueueAsync()
    {
        while (!Cts.IsCancellationRequested || !WriteQueue.IsEmpty)
        {
            if (WriteQueue.IsEmpty)
            {
                await Task.Delay(10);
                continue;
            }
            await FileSemaphore.WaitAsync();
            try
            {
                while (WriteQueue.TryDequeue(out (string Category, string Setting, string Value, bool IsRemove, bool IsCategoryRemove) item)) Apply(item);
                await SaveAsync();
            }
            catch (Exception ex)
            {
                Log($"Could not save settings to {FilePath}.", ex);
            }
            finally { FileSemaphore.Release(); }
        }
    }

    private void Apply((string Category, string Setting, string Value, bool IsRemove, bool IsCategoryRemove) item)
    {
        if (item.IsCategoryRemove) Categories.Remove(item.Category);
        else if (item.IsRemove)
        {
            if (Categories.TryGetValue(item.Category, out Dictionary<string, string>? existing)) existing.Remove(item.Setting);
        }
        else
        {
            if (!Categories.TryGetValue(item.Category, out Dictionary<string, string>? dict)) Categories[item.Category] = dict = new();
            dict[item.Setting] = item.Value;
        }
    }

    private async Task SaveAsync()
    {
        string content = Serialize();
        string temporary = FilePath + ".tmp";
        await File.WriteAllTextAsync(temporary, Encryptor is null ? content : Encryptor.Encrypt(content));
        File.Move(temporary, FilePath, true);
    }
}