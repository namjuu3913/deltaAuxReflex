using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace DeltaAux.Tests
{
    /// <summary>
    /// Checks that components can be saved in scenes · prefabs.
    /// Unity only saves MonoBehaviours · ScriptableObjects from scripts where "class name = file name".
    /// Put inside another file, AddComponent from code still works, but saved scenes · prefabs show "missing script"
    /// (the issue where Targetable lived in CombatCore.cs and lock-on · radar broke entirely).
    /// </summary>
    public sealed class ScriptAssetTests
    {
        [Test]
        public void EveryComponent_HasItsOwnScriptFile()
        {
            var asm = typeof(DeltaAux.Combat.Targetable).Assembly;
            var withScript = new HashSet<System.Type>(
                AssetDatabase.FindAssets("t:MonoScript", new[] { "Assets/DeltaAux" })
                    .Select(g => AssetDatabase.LoadAssetAtPath<MonoScript>(AssetDatabase.GUIDToAssetPath(g)))
                    .Where(s => s != null && s.GetClass() != null)
                    .Select(s => s.GetClass()));
            var bad = asm.GetTypes()
                .Where(t => !t.IsAbstract && !t.IsGenericType &&
                            (typeof(MonoBehaviour).IsAssignableFrom(t) || typeof(ScriptableObject).IsAssignableFrom(t)))
                .Where(t => !withScript.Contains(t))
                .Select(t => t.FullName)
                .ToList();
            Assert.IsEmpty(bad, "move these to a file named after the class: " + string.Join(", ", bad));
        }
    }
}
