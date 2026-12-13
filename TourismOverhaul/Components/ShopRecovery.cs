using Colossal.Serialization.Entities;
using Unity.Entities;

namespace TourismOverhaul.Components
{
    /// <summary>
    /// The over-built shop recovery's progress, held on a singleton so it survives a reload.
    ///
    /// Up to 2.2.1 it was created when a city loaded over-built, and kept with
    /// <see cref="m_Finished"/> set once the ramp ended, so a recovery ran at most once per city.
    /// Nothing creates it any more; it stays registered so saves that hold one still load, and a
    /// recovery in progress in such a save runs to its end. See ShopRecoverySystem.
    /// </summary>
    public struct ShopRecoveryData : IComponentData, ISerializable
    {
        /// <summary>Layout version, written first. Add fields at the end and bump it.</summary>
        private const int kVersion = 1;

        /// <summary>Simulation frame the recovery began on.</summary>
        public uint m_StartFrame;

        /// <summary>Set once the ramp has run its course; the cap no longer applies.</summary>
        public byte m_Finished;

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            writer.Write(kVersion);
            writer.Write(m_StartFrame);
            writer.Write(m_Finished);
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            reader.Read(out int version);
            reader.Read(out m_StartFrame);
            reader.Read(out m_Finished);
        }
    }
}
