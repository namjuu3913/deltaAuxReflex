using System.Linq;
using DeltaAux.Input;
using NUnit.Framework;

namespace DeltaAux.Tests
{
    /// <summary>keybindings.json notation → Input System path.</summary>
    public sealed class KeyBindingsTests
    {
        [Test]
        public void ShortNames_MapToInputSystemPaths()
        {
            Assert.AreEqual("<Keyboard>/q", KeyBindings.KeyboardPath("q"));
            Assert.AreEqual("<Mouse>/leftButton", KeyBindings.KeyboardPath("mouse:left"));
            Assert.AreEqual("<Keyboard>/numpad5", KeyBindings.KeyboardPath("<Keyboard>/numpad5"), "paths pass through unchanged");
            Assert.IsNull(KeyBindings.KeyboardPath(" "));
        }

        [Test]
        public void Defaults_UniqueActions_AllDevicesCovered()
        {
            var d = KeyBindings.Defaults();
            Assert.AreEqual(d.Length, d.Select(e => e.action).Distinct().Count(), "no duplicate action names");
            var shoot = d.First(e => e.action == KeyBindings.Shoot);
            CollectionAssert.Contains(shoot.keyboardMouse, "mouse:left");
            CollectionAssert.Contains(shoot.hotas, "R1");
            CollectionAssert.Contains(shoot.xr, "RightTrigger");
            Assert.IsNotNull(KeyBindings.Get(KeyBindings.Chaff));
            Assert.IsTrue(KeyBindings.XrPaths(KeyBindings.Shoot).All(p => p.StartsWith("<XRController>")));
        }
    }
}
