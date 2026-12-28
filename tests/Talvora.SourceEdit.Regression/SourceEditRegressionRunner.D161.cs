using Talvora.Tools;

internal static partial class SourceEditRegressionRunner
{
    // D161: an anchor that contains itself used to overflow the stack, which ends the whole service.
    public static async Task D161YamlSelfReferenceAsync()
    {
        var root = Directory.CreateTempSubdirectory("talvora-d161-").FullName;
        try
        {
            var path = Path.Combine(root, "a.yaml");
            foreach (var text in new[] { "&a [*a]\n", "x: &a\n  y: *a\n", "&a [[*a, *a]]\n" })
            {
                await File.WriteAllTextAsync(path, text);
                foreach (var action in new Func<Task>[]
                {
                    () => StructuredConfigTools.YamlGet(path),
                    () => StructuredConfigTools.YamlSet(path, "/0", "1"),
                    () => StructuredConfigTools.YamlDelete(path, "/0"),
                })
                {
                    try
                    {
                        await action();
                    }
                    catch (InvalidDataException)
                    {
                        continue;
                    }

                    throw new InvalidOperationException("D161: a self-containing YAML anchor was accepted: " + text);
                }

                if (await File.ReadAllTextAsync(path) != text)
                {
                    throw new InvalidOperationException("D161: a refused YAML file was changed");
                }
            }

            // The same anchor used twice side by side is ordinary YAML.
            await File.WriteAllTextAsync(path, "base: &b\n  - 1\nuses:\n  - *b\n  - *b\n");
            var shared = await StructuredConfigTools.YamlGet(path, "/uses", indented: false);
            if (shared.ValueJson != "[[\"1\"],[\"1\"]]")
            {
                throw new InvalidOperationException("D161: a shared anchor changed: " + shared.ValueJson);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
