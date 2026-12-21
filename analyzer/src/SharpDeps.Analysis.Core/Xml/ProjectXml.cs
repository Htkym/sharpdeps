namespace SharpDeps.Analysis.Core.Xml;

using System.Xml.Linq;

public static class ProjectXml
{
    public static string? GetAttributeOrChildValue(XElement element, string name)
        => element.Attributes()
               .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
               ?.Value
           ?? element.Elements()
               .FirstOrDefault(child => string.Equals(child.Name.LocalName, name, StringComparison.OrdinalIgnoreCase))
               ?.Value;

    public static string? GetPropertyValue(XElement root, string propertyName)
        => root
            .Descendants()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, propertyName, StringComparison.OrdinalIgnoreCase))
            ?.Value
            ?.Trim();

    public static string ReadProjectSdk(XElement root)
        => string.Join(
               ";",
               new[] { root.Attribute("Sdk")?.Value }.Concat(root.Elements()
                   .Select(element => element.Name.LocalName switch
                   {
                       "Sdk" => element.Attribute("Name")?.Value,
                       "Import" => element.Attribute("Sdk")?.Value,
                       _ => null
                   }))
                   .Where(value => !string.IsNullOrWhiteSpace(value))
                   .Cast<string>());
}
