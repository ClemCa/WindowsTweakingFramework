namespace WindowsTweakingFramework;

public sealed partial record PaletteTheme
{
    internal sealed record Layout
    {
        internal Color Backdrop { get; init; }
        internal float Width { get; init; } = .5f;
        internal float Height { get; init; } = .1f;
        internal float Radius { get; init; }
        internal Paint Box { get; init; }
        internal Paint Results { get; init; }
        internal Typeface QueryFont { get; init; } = Typeface.Default;
        internal Typeface RowFont { get; init; } = Typeface.Default;
        internal float QuerySize { get; init; } = 12;
        internal float RowSize { get; init; } = 12;
        internal int RowHeight { get; init; } = 28;
        internal float Gap { get; init; }
        internal DrawPixels? Logo { get; init; }
        internal float LogoSize { get; init; } = .5f;
        internal Color Foreground { get; init; } = Colors.Black;
    }

    internal Layout? Custom { get; private init; }
    private Layout Style => Custom ?? new Layout();

    /// <summary>Keep plain black text and keyboard behavior. Remove all window chrome and decoration.</summary>
    public PaletteTheme Unstyled() => this with
    {
        Background = default, Input = default, Accent = Colors.Black, Muted = Colors.Black,
        Selection = default, HighlightMatches = false, Custom = new()
    };

    public PaletteTheme Backdrop(Color color) => this with { Custom = Style with { Backdrop = color } };

    /// <summary>Width and height are fractions of the display. Radius is a fraction of box height.</summary>
    public PaletteTheme SearchBox(float width, float height, Paint fill, Typeface font, float fontSize,
        float radius = 0)
    {
        if (!(width > 0 && width <= 1)) throw new ArgumentOutOfRangeException(nameof(width));
        if (!(height > 0 && height < 1)) throw new ArgumentOutOfRangeException(nameof(height));
        if (!(radius >= 0 && radius <= .5f)) throw new ArgumentOutOfRangeException(nameof(radius));
        if (!(fontSize > 0 && fontSize <= 512)) throw new ArgumentOutOfRangeException(nameof(fontSize));
        return this with { Custom = Style with { Width = width, Height = height, Box = fill,
            Radius = radius, QueryFont = font, QuerySize = fontSize } };
    }

    /// <summary>Row height and type size use logical pixels. Gap is relative to the search box height.</summary>
    public PaletteTheme Results(Paint fill, Typeface font, float fontSize, int rowHeight, float gap = 0)
    {
        if (rowHeight is < 1 or > 1024) throw new ArgumentOutOfRangeException(nameof(rowHeight));
        if (!(fontSize > 0 && fontSize <= rowHeight)) throw new ArgumentOutOfRangeException(nameof(fontSize));
        if (!(gap >= 0 && gap <= 1)) throw new ArgumentOutOfRangeException(nameof(gap));
        return this with { Custom = Style with { Results = fill, RowFont = font, RowSize = fontSize,
            RowHeight = rowHeight, Gap = gap } };
    }

    public PaletteTheme TextColors(Color text, Color matches, Paint selection) => this with
    {
        Custom = Style with { Foreground = text }, Accent = matches, Selection = selection, HighlightMatches = true
    };

    /// <summary>Decode an embedded image once. Size is relative to the input height.</summary>
    public PaletteTheme Logo(Stream image, float size = .5f)
    {
        if (!(size > 0 && size <= 1)) throw new ArgumentOutOfRangeException(nameof(size));
        using (image)
            return this with { Custom = Style with { Logo = Rendering.BarRenderer.DecodeImage(image), LogoSize = size } };
    }
}
