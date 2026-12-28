using System.Buffers.Binary;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CsHighlights.Heat;

namespace CsHighlights.Player;

internal sealed record HeatRadar(string Key, bool Lower, BitmapSource? Image, BitmapSource? Details, bool[]? Mask, Rect Bounds)
{
    private const int N = HeatField.N;

    private static BitmapSource? Open(string key, bool lower, int decode)
    {
        if (HeatMaps.Lookup(key) == null || !HeatData.SafeMap(key)) return null;
        var name = key + (lower ? "_lower.png" : ".png");
        string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs","cs-demo-manager","resources","static","images","maps","cs2","radars",name);
        if (!File.Exists(file)) return null;
        byte[] data = HeatData.ReadSmall(file,8<<20);
        if (data.Length < 48 || BinaryPrimitives.ReadUInt64BigEndian(data) != 0x89504E470D0A1A0AUL ||
            BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16)) is < 256 or > 4096 ||
            !data.AsSpan(16,4).SequenceEqual(data.AsSpan(20,4))) return null;
        using var source = new MemoryStream(data,false);
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        img.DecodePixelWidth = decode;
        img.StreamSource = source;
        img.EndInit();
        img.Freeze();
        return img;
    }

    internal static BitmapSource? Thumb(string key)
    {
        try { return Open(key,false,96); }
        catch (Exception) { return null; }
    }

    internal static BitmapSource Pixels(int side, byte[] bgra)
    {
        var result = BitmapSource.Create(side,side,96,96,PixelFormats.Bgra32,null,bgra,4*side);
        result.Freeze();
        return result;
    }

    internal static HeatRadar Read(string key, bool lower)
    {
        HeatRadar NoMap() => new(key,lower,null,null,null,new(0,0,1,1));
        const int width = 1024;
        try
        {
            var image = Open(key,lower,width);
            if (image == null || image.PixelWidth!=width || image.PixelHeight!=width) return NoMap();
            var raw = new FormatConvertedBitmap(image,PixelFormats.Bgra32,null,0);
            var data = new byte[width*width*4];
            raw.CopyPixels(data,width*4,0);
            var pixels = new byte[N*N];
            for (int y=0;y<width;y++)
            for (int x=0;x<width;x++)
            {
                int i=(y*width+x)*4;
                if (data[i+3] >= 112) pixels[(y>>2)*N+(x>>2)]++;
                // Desaturate the artwork so the gradient has a single meaning.
                int luma=(data[i]*2+data[i+1]*7+data[i+2])/10;
                int tone=Math.Min(220, 14+luma*3/4);
                data[i]=(byte)(tone+13);
                data[i+1]=(byte)(tone+3);
                data[i+2]=(byte)(tone-6);
            }
            var mask = pixels.Select(p=>p>=6).ToArray();
            int l=N,t=N,b=0,r=0;
            for (int i=0;i<mask.Length;i++)
            {
                if (!mask[i]) continue;
                l=Math.Min(l,i%N);
                t=Math.Min(t,i/N);
                r=Math.Max(r,i%N+1);
                b=Math.Max(b,i/N+1);
            }
            if (l>=r || t>=b) return NoMap();
            // Preserve crate, stair and wall outlines above the heat layer.
            // The density calculation uses only the footprint, never this relief.
            var details = new byte[data.Length];
            for (int y=1;y<width-1;y++)
            for (int x=1;x<width-1;x++)
            {
                int i=(y*width+x)*4;
                if (data[i+3]<112) continue;
                int luma=data[i+1];
                int edge=4*luma-data[i-3]-data[i+5]-data[i-4*width+1]-data[i+4*width+1];
                byte color=(byte)(edge>0 ? 250 : 8);
                details[i]=details[i+1]=details[i+2]=color;
                details[i+3]=(byte)Math.Clamp((Math.Abs(edge)-3)*2,0,155);
            }
            return new(key,lower,Pixels(width,data),Pixels(width,details),mask,new((double)l/N,(double)t/N,(double)(r-l)/N,(double)(b-t)/N));
        }
        catch (Exception) { return NoMap(); }
    }
}
