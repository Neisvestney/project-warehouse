namespace ProjectWarehouse.Server.Infrastructure.Files;

public static class DataFileNames
{
    public static string Sanitize(string? raw)
    {
        var name = Path.GetFileName((raw ?? "").Replace('\\', '/')).Trim();
        name = new string(name.Where(c => !char.IsControl(c)).ToArray());

        if (name.Length == 0) return "file";
        if (name.Length <= 256) return name;

        var extension = Path.GetExtension(name);
        if (extension.Length > 16) extension = "";
        return name[..(256 - extension.Length)] + extension;
    }
}
