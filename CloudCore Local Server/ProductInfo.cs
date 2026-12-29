using System.Reflection;

namespace CloudCoreLocalServer;

internal static class ProductInfo
{
    private static readonly Assembly ProductAssembly = typeof(ProductInfo).Assembly;

    internal static string Name { get; } =
        ProductAssembly.GetCustomAttribute<AssemblyProductAttribute>()!.Product;

    internal static string Publisher { get; } =
        ProductAssembly.GetCustomAttribute<AssemblyCompanyAttribute>()!.Company;

    internal static string Version { get; } =
        ProductAssembly.GetName().Version!.ToString(3);

    internal static Uri Website { get; } = new(
        ProductAssembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(metadata => metadata.Key == "Website").Value!);
}
