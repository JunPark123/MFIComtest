using FujiIndexTest;

namespace IMusUsbTest;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        try
        {
            var channels = Channel.Load(Path.Combine(AppContext.BaseDirectory, "config"));
            if (channels.Count == 0) throw new InvalidDataException("등록된 iMus 채널이 없습니다.");
            Application.Run(new MainForm(channels));
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "iMus USB 테스트", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
