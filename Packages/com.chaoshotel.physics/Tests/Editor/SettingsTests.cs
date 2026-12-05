using NUnit.Framework;
using ChaosHotel.Physics.Fracture;
using ChaosHotel.Physics.Structure;

namespace ChaosHotel.Physics.Tests
{
    public class SettingsTests
    {
        [Test]
        public void ServicesFallBackToDefaultSettings()
        {
            var fracture = new FractureService();
            Assert.That(fracture.Settings, Is.SameAs(ChaosPhysicsSettings.Default));
            Assert.That(fracture.MaxDebris, Is.EqualTo(ChaosPhysicsSettings.Default.maxDebris));
            Assert.That(new FractureService(null).Settings, Is.SameAs(ChaosPhysicsSettings.Default));
            Assert.DoesNotThrow(() => new StructureService());
        }
    }
}
