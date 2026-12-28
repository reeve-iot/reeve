using System.Text.Json;
using Microsoft.Extensions.Configuration;

namespace Reeve.Infrastructure.Configuration.Managed;

public interface ISecretFormConfigurationProvider
{
}

public static class ManagedDirectoryConfiguration
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(30);

    public static ManagedDirectoryState AddManagedDirectory(this ConfigurationManager configuration)
        => configuration.AddManagedDirectory(TimeProvider.System);

    public static ManagedDirectoryState AddManagedDirectory(this ConfigurationManager configuration, TimeProvider time)
    {
        var directory = configuration[$"{ManagedOptions.SectionName}:{nameof(ManagedOptions.Directory)}"];
        if (string.IsNullOrWhiteSpace(directory)) return ManagedDirectoryState.None;
        var state = new ManagedDirectoryState(directory);
        ((IConfigurationBuilder)configuration).Add(new ManagedDirectorySource(directory, state, time));
        return state;
    }

    private sealed class ManagedDirectorySource(string directory, ManagedDirectoryState state, TimeProvider time) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new ManagedDirectoryProvider(directory, state, time);
    }

    private sealed class ManagedDirectoryProvider : ConfigurationProvider, ISecretFormConfigurationProvider, IDisposable
    {
        private static readonly JsonDocumentOptions ParseOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

        private readonly string directory;
        private readonly ManagedDirectoryState state;
        private readonly ITimer timer;
        private int refreshing;

        public ManagedDirectoryProvider(string directory, ManagedDirectoryState state, TimeProvider time)
        {
            this.directory = directory;
            this.state = state;
            timer = time.CreateTimer(_ => Refresh(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public override void Load()
        {
            Data = ReadAll(directory);
            timer.Change(PollInterval, PollInterval);
        }

        public void Dispose() => timer.Dispose();

        internal static Dictionary<string, string?> ReadAll(string directory)
        {
            try
            {
                return ReadOnce(directory);
            }
            catch (ManagedDirectoryException exception) when (exception.Vanished)
            {
                return ReadOnce(directory);
            }
        }

        private static Dictionary<string, string?> ReadOnce(string directory)
        {
            string[] files;
            try
            {
                if (!Directory.Exists(directory)) throw new ManagedDirectoryException(directory, "does not exist");
                files = Directory.EnumerateFiles(directory, "*.json").Order(StringComparer.Ordinal).ToArray();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new ManagedDirectoryException(directory, "cannot be read", exception is FileNotFoundException or DirectoryNotFoundException);
            }

            var merged = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                foreach (var (key, value) in ReadFile(file)) merged[key] = value;
            }

            return merged;
        }

        private static Dictionary<string, string?> ReadFile(string file)
        {
            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new ManagedDirectoryException(file, "cannot be read", exception is FileNotFoundException or DirectoryNotFoundException);
            }

            try
            {
                using var document = JsonDocument.Parse(text, ParseOptions);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    throw new ManagedDirectoryException(file, "does not hold a JSON object");
                var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                Flatten(document.RootElement, string.Empty, data);
                return data;
            }
            catch (JsonException exception)
            {
                throw new ManagedDirectoryException(file, $"is not valid JSON (line {(exception.LineNumber ?? 0) + 1})");
            }
        }

        private static void Flatten(JsonElement element, string path, Dictionary<string, string?> data)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    FlattenObject(element, path, data);
                    break;
                case JsonValueKind.Array:
                    FlattenArray(element, path, data);
                    break;
                default:
                    if (!data.TryAdd(path, element.ToString()))
                        throw new JsonException("A key is given twice.");
                    break;
            }
        }

        private static void FlattenObject(JsonElement element, string path, Dictionary<string, string?> data)
        {
            var any = false;
            foreach (var property in element.EnumerateObject())
            {
                any = true;
                Flatten(property.Value, path.Length == 0 ? property.Name : $"{path}:{property.Name}", data);
            }

            if (!any && path.Length > 0) data[path] = null;
        }

        private static void FlattenArray(JsonElement element, string path, Dictionary<string, string?> data)
        {
            var index = 0;
            foreach (var item in element.EnumerateArray())
                Flatten(item, $"{path}:{index++}", data);
            if (index == 0 && path.Length > 0) data[path] = null;
        }

        private void Refresh()
        {
            if (Interlocked.Exchange(ref refreshing, 1) != 0) return;
            try
            {
                var changed = false;
                try
                {
                    var next = ReadAll(directory);
                    changed |= state.SetFault(null);
                    if (!SameContent(next, Data))
                    {
                        Data = next;
                        changed = true;
                    }
                }
                catch (ManagedDirectoryException exception)
                {
                    changed |= state.SetFault(exception.Message);
                }

                if (changed) OnReload();
            }
            finally { Volatile.Write(ref refreshing, 0); }
        }

        private static bool SameContent(Dictionary<string, string?> next, IDictionary<string, string?> current) =>
            next.Count == current.Count
            && next.All(pair => current.TryGetValue(pair.Key, out var value) && string.Equals(value, pair.Value, StringComparison.Ordinal));
    }
}
