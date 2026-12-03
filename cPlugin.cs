using CSiAPIv1;
using BeamSchedulePlugin;

namespace RBBeamScheduleAutomation;

public class cPlugin : cPluginContract
{
    public int Info(ref string text)
    {
        text = "RB Beam Schedule Automation: exports a draft schedule of ETABS concrete beam design demands. "
            + "Reinforcement proposals and detailing require engineering review.";
        return 0;
    }

    public void Main(ref cSapModel sapModel, ref cPluginCallback pluginCallback)
    {
        int errorCode = 0;
        try
        {
            using var form = new BeamScheduleForm(sapModel);
            form.ShowDialog();
        }
        catch (Exception ex)
        {
            errorCode = 1;
            MessageBox.Show(
                $"The plugin could not start:{Environment.NewLine}{ex}",
                "RB Beam Schedule Automation",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
        finally
        {
            pluginCallback.Finish(errorCode);
        }
    }
}
