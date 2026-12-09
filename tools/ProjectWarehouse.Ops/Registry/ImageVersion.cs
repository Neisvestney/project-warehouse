namespace ProjectWarehouse.Ops.Registry;

public readonly record struct ImageVersion(string Tag, Version Number) : IComparable<ImageVersion>
{
    public const int MaxSequence = 65534;

    public bool IsCalVer => Number.Revision >= 0;

    public static bool TryParse(string tag, out ImageVersion version)
    {
        version = default;
        if (!tag.All(character => char.IsAsciiDigit(character) || character == '.')
            || !Version.TryParse(tag, out var number)
            || number.Build < 0)
        {
            return false;
        }

        if (number.Revision >= 0
            && (tag != number.ToString()
                || number.Major is < 1000 or > 9999
                || number.Minor is < 1 or > 12
                || number.Build < 1 || number.Build > DateTime.DaysInMonth(number.Major, number.Minor)
                || number.Revision is < 1 or > MaxSequence))
        {
            return false;
        }

        version = new ImageVersion(tag, number);
        return true;
    }

    public static IEnumerable<ImageVersion> Published(IEnumerable<string> tags)
    {
        foreach (var tag in tags)
        {
            if (TryParse(tag, out var version))
                yield return version;
        }
    }

    public static ImageVersion? Latest(IEnumerable<string> tags) =>
        Published(tags).Select(version => (ImageVersion?)version).Max();

    public static ImageVersion? Next(IEnumerable<string> tags, DateOnly day)
    {
        var sequence = Published(tags)
            .Where(version => version.IsCalVer && version.Number.Major == day.Year
                && version.Number.Minor == day.Month && version.Number.Build == day.Day)
            .Select(version => version.Number.Revision)
            .DefaultIfEmpty(0)
            .Max();

        if (sequence == MaxSequence)
            return null;

        var number = new Version(day.Year, day.Month, day.Day, sequence + 1);
        return new ImageVersion(number.ToString(), number);
    }

    public int CompareTo(ImageVersion other)
    {
        var format = IsCalVer.CompareTo(other.IsCalVer);
        return format != 0 ? format : Number.CompareTo(other.Number);
    }

    public override string ToString() => Tag;
}
