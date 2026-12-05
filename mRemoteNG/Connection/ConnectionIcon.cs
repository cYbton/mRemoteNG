using System;
using System.ComponentModel;
using System.Runtime.Versioning;
using mRemoteNG.App;
using mRemoteNG.App.Info;


namespace mRemoteNG.Connection
{
    [SupportedOSPlatform("windows")]
    public class ConnectionIcon : StringConverter
    {
        public static string[] Icons = { };

        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context)
        {
            return new StandardValuesCollection(Icons);
        }

        public override bool GetStandardValuesExclusive(ITypeDescriptorContext? context)
        {
            return true;
        }

        public override bool GetStandardValuesSupported(ITypeDescriptorContext? context)
        {
            return true;
        }

        public static System.Drawing.Icon? FromString(string iconName)
        {
            try
            {
                string iconPath = $"{GeneralAppInfo.HomePath}\\Icons\\{iconName}.ico";

                // sysprep fork: mRemoteNG's own icons are in Icons\mRemoteNG - connection files written for the
                // original layout name them without a folder ("Windows", the default "mRemoteNG")
                if (!System.IO.File.Exists(iconPath) && !iconName.Contains('\\') && !iconName.Contains('/'))
                    iconPath = $"{GeneralAppInfo.HomePath}\\Icons\\mRemoteNG\\{iconName}.ico";

                if (System.IO.File.Exists(iconPath))
                {
                    System.Drawing.Icon nI = new(iconPath);
                    return nI;
                }
            }
            catch (Exception ex)
            {
                Runtime.MessageCollector.AddMessage(Messages.MessageClass.ErrorMsg, $"Couldn't get Icon from String" + Environment.NewLine + ex.Message);
            }

            return null;
        }

        // sysprep fork: the icon at exactly this size, scaled down from the smallest image of the icon file that is
        // at least as large. new Icon(icon, size) takes the nearest image - at 20 px the 16 px one, which was then
        // stretched (blurry icons in the connection tree and on the tabs).
        public static System.Drawing.Bitmap Render(System.Drawing.Icon icon, System.Drawing.Size size)
        {
            using System.Drawing.Icon source = new(icon, SmallestImageAtLeast(icon, size));
            using System.Drawing.Bitmap rendered = source.ToBitmap();
            System.Drawing.Bitmap result = new(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using System.Drawing.Graphics gr = System.Drawing.Graphics.FromImage(result);
            gr.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            gr.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            gr.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
            gr.DrawImage(rendered, new System.Drawing.Rectangle(System.Drawing.Point.Empty, size));
            return result;
        }

        // The image sizes from the icon's directory (ICONDIR); the largest one when none is large enough
        private static System.Drawing.Size SmallestImageAtLeast(System.Drawing.Icon icon, System.Drawing.Size size)
        {
            System.Drawing.Size best = System.Drawing.Size.Empty;
            System.Drawing.Size largest = System.Drawing.Size.Empty;
            try
            {
                using System.IO.MemoryStream stream = new();
                icon.Save(stream);
                byte[] data = stream.ToArray();
                int count = data.Length >= 6 ? BitConverter.ToUInt16(data, 4) : 0;
                for (int i = 0; i < count && 6 + 16 * (i + 1) <= data.Length; i++)
                {
                    int width = data[6 + 16 * i] == 0 ? 256 : data[6 + 16 * i];
                    int height = data[7 + 16 * i] == 0 ? 256 : data[7 + 16 * i];
                    if (width > largest.Width) largest = new System.Drawing.Size(width, height);
                    if (width >= size.Width && height >= size.Height && (best.IsEmpty || width < best.Width))
                        best = new System.Drawing.Size(width, height);
                }
            }
            catch (Exception)
            {
                // an icon without its file data: the nearest image as before
            }

            if (!best.IsEmpty) return best;
            return largest.IsEmpty ? size : largest;
        }
    }
}