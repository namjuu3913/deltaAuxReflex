using DeltaAux.Flight;
using NUnit.Framework;

namespace DeltaAux.Tests
{
    /// <summary>Shared setup for all PlayMode tests — disables Floating Origin auto-attach (some tests place the test ship far from the origin).</summary>
    [SetUpFixture]
    public sealed class TestGlobalSetup
    {
        [OneTimeSetUp]
        public void Setup() => FloatingOrigin.AutoAttach = false;

        [OneTimeTearDown]
        public void TearDown() => FloatingOrigin.AutoAttach = true;
    }
}
