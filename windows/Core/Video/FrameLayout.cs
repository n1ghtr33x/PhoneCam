namespace PhoneCam.Core.Video;

/// <summary>Настройки выходной картинки, которые применяет студия.</summary>
public sealed record PictureOptions
{
    public int OutputWidth { get; init; } = 1920;
    public int OutputHeight { get; init; } = 1080;
    /// <summary>true — вписать кадр целиком с полями, false — заполнить, обрезав лишнее.</summary>
    public bool Fit { get; init; }
    public double Zoom { get; init; } = 1;
    /// <summary>Сдвиг видимой области при зуме, −1…1.</summary>
    public double PanX { get; init; }
    public double PanY { get; init; }
    /// <summary>Обрезка краёв, доля стороны кадра 0…0,45.</summary>
    public double CropLeft { get; init; }
    public double CropTop { get; init; }
    public double CropRight { get; init; }
    public double CropBottom { get; init; }
    public bool FlipHorizontal { get; init; }
    public bool FlipVertical { get; init; }
    public double Brightness { get; init; }
    public double Contrast { get; init; } = 1;
    public double Saturation { get; init; } = 1;
}

/// <summary>Геометрия: какая часть исходного кадра в какое место выхода попадает.</summary>
public static class FrameLayout
{
    public static ProcessOptions Compute(int width, int height, PictureOptions o)
    {
        double left = Math.Clamp(o.CropLeft, 0, 0.45) * width, top = Math.Clamp(o.CropTop, 0, 0.45) * height;
        double w = width - left - Math.Clamp(o.CropRight, 0, 0.45) * width;
        double h = height - top - Math.Clamp(o.CropBottom, 0, 0.45) * height;

        double outputAspect = (double)o.OutputWidth / o.OutputHeight;
        int dstWidth = o.OutputWidth, dstHeight = o.OutputHeight;
        if (o.Fit)
        {
            double aspect = w / h;
            if (aspect < outputAspect) dstWidth = Even(o.OutputHeight * aspect, o.OutputWidth);
            else dstHeight = Even(o.OutputWidth / aspect, o.OutputHeight);
        }
        else if (w / h > outputAspect)
        {
            double cropped = h * outputAspect;
            left += (w - cropped) / 2;
            w = cropped;
        }
        else
        {
            double cropped = w / outputAspect;
            top += (h - cropped) / 2;
            h = cropped;
        }

        double zoom = Math.Clamp(o.Zoom, 1, 10);
        double zoomedWidth = Math.Max(w / zoom, 2), zoomedHeight = Math.Max(h / zoom, 2);
        left += (w - zoomedWidth) / 2 * (1 + Math.Clamp(o.PanX, -1, 1));
        top += (h - zoomedHeight) / 2 * (1 + Math.Clamp(o.PanY, -1, 1));

        return new ProcessOptions
        {
            SrcX = left, SrcY = top, SrcWidth = zoomedWidth, SrcHeight = zoomedHeight,
            DstX = (o.OutputWidth - dstWidth) / 2 & ~1, DstY = (o.OutputHeight - dstHeight) / 2 & ~1,
            DstWidth = dstWidth, DstHeight = dstHeight,
            FlipHorizontal = o.FlipHorizontal ? 1 : 0, FlipVertical = o.FlipVertical ? 1 : 0,
            Brightness = Math.Clamp(o.Brightness, -1, 1),
            Contrast = Math.Clamp(o.Contrast, 0, 2),
            Saturation = Math.Clamp(o.Saturation, 0, 2),
        };
    }

    /// <summary>Точка превью (0…1) → точка исходного кадра (0…1). null — попали в поля.</summary>
    public static (double X, double Y)? ToSource(double x, double y, int width, int height, PictureOptions options)
    {
        var layout = Compute(width, height, options);
        double u = (x * options.OutputWidth - layout.DstX) / layout.DstWidth;
        double v = (y * options.OutputHeight - layout.DstY) / layout.DstHeight;
        if (u is < 0 or > 1 || v is < 0 or > 1) return null;
        if (options.FlipHorizontal) u = 1 - u;
        if (options.FlipVertical) v = 1 - v;
        return (Math.Clamp((layout.SrcX + u * layout.SrcWidth) / width, 0, 1),
            Math.Clamp((layout.SrcY + v * layout.SrcHeight) / height, 0, 1));
    }

    /// <summary>Обратно к ToSource: точка исходного кадра → точка превью. За краями превью выходит за 0…1.</summary>
    public static (double X, double Y) ToOutput(double x, double y, int width, int height, PictureOptions options)
    {
        var layout = Compute(width, height, options);
        double u = (x * width - layout.SrcX) / layout.SrcWidth, v = (y * height - layout.SrcY) / layout.SrcHeight;
        if (options.FlipHorizontal) u = 1 - u;
        if (options.FlipVertical) v = 1 - v;
        return ((layout.DstX + u * layout.DstWidth) / options.OutputWidth, (layout.DstY + v * layout.DstHeight) / options.OutputHeight);
    }

    private static int Even(double value, int limit) => Math.Clamp((int)Math.Round(value / 2) * 2, 2, limit);
}
