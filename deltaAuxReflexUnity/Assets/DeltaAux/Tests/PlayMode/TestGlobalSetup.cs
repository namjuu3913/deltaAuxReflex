using DeltaAux.Flight;
using NUnit.Framework;

namespace DeltaAux.Tests
{
    /// <summary>PlayMode 테스트 전체 공통 설정 — Floating Origin 자동 부착을 끔 (테스트 기체를 원점에서 멀리 두는 테스트가 있음).</summary>
    [SetUpFixture]
    public sealed class TestGlobalSetup
    {
        [OneTimeSetUp]
        public void Setup() => FloatingOrigin.AutoAttach = false;

        [OneTimeTearDown]
        public void TearDown() => FloatingOrigin.AutoAttach = true;
    }
}
