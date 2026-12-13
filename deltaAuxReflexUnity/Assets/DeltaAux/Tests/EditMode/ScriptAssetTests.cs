using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace DeltaAux.Tests
{
    /// <summary>
    /// 씬 · 프리팹에 저장할 수 있는 컴포넌트인지 검사.
    /// Unity는 MonoBehaviour · ScriptableObject를 "클래스 이름 = 파일 이름"인 스크립트로만 저장한다.
    /// 다른 파일 안에 넣으면 코드로 AddComponent할 땐 되지만, 저장된 씬 · 프리팹에서는 "missing script"가 된다
    /// (Targetable이 CombatCore.cs 안에 있어서 락온 · 레이더가 통째로 안 되던 문제).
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
            Assert.IsEmpty(bad, "클래스 이름과 같은 파일로 옮겨야 함: " + string.Join(", ", bad));
        }
    }
}
