using Game;

namespace TourismOverhaul.Systems
{
    /// <summary>
    /// Retired. Tourist markers are now found and drawn by <see cref="TouristMarkerRenderSystem"/>
    /// alone, in one Burst job, without the TouristOutline tag this system used to add and remove.
    ///
    /// Kept only so Mod.cs, which still registers it, compiles; it disables itself on creation and
    /// never updates. Delete this file together with its registration in Mod.cs.
    ///
    /// No cleanup of old tags is needed: TouristOutline implements neither ISerializable nor
    /// IEmptySerializable, so it was never written into a save, and a running session cannot hold
    /// tags from the previous build because changing the mod needs a restart.
    /// </summary>
    public partial class TouristHighlightSystem : GameSystemBase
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
