using Game;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// RETIRED. Delete this file together with its registration in Mod.cs.
    ///
    /// It overwrote two fields of the city's Tourism component. m_CurrentTourists is now written by
    /// TouristDemandSystem straight after its census (see ReportCurrentTourists there), and
    /// m_AverageTourists is no longer written, because nothing in game 1.7 reads it. Kept only
    /// until Mod.cs stops registering it, and stood down on creation so it never updates.
    /// </summary>
    public partial class TourismReportingSystem : GameSystemBase
    {
        protected override void OnCreate()
        {
            base.OnCreate();
            Enabled = false;
        }

        protected override void OnUpdate()
        {
        }
    }
}
