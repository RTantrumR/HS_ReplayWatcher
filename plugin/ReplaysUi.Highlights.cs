using System.Collections.Generic;
using UnityEngine;

namespace HsPuzzleBridge
{
    /// <summary>
    /// A game with turns the player highlighted while playing (<see cref="HighlightNote"/>) shows how many: the game's star
    /// with the count on it, as the hand's count sits on its card backs, before the game's length in its band.
    /// </summary>
    internal static partial class ReplaysUi
    {
        private static Mesh _highlightMesh;
        private static Material _highlightMaterial;

        private static void SetUpHighlights(RowParts p, int count, Transform heroName)
        {
            var star = Star();
            if (count <= 0 || star == null || heroName == null) return;
            if (_highlightMaterial == null) _highlightMaterial = new Material(GlyphMaterial()) { mainTexture = star, name = "RowHighlight" };
            p.Highlights = new GameObject("ReplayHighlights").transform;
            p.Highlights.SetParent(p.Root, false);
            var go = new GameObject("Star");
            p.HighlightStar = go.transform;
            p.HighlightStar.SetParent(p.Highlights, false);
            go.AddComponent<MeshFilter>().sharedMesh = StarMesh();
            go.AddComponent<MeshRenderer>().sharedMaterial = _highlightMaterial;
            p.HighlightCount = NewText(heroName, "ReplayHighlightCount", count.ToString(), p.Highlights);
        }

        /// <summary>The star of the texture's middle on a unit square of the page's plane, as the glyphs are laid.</summary>
        private static Mesh StarMesh()
        {
            if (_highlightMesh != null) return _highlightMesh;
            const float u0 = 11f / 64f, u1 = 53f / 64f, v0 = 12f / 64f, v1 = 54f / 64f;
            _highlightMesh = new Mesh { name = "ReplayHighlightStar" };
            _highlightMesh.SetVertices(new List<Vector3> { new Vector3(-0.5f, 0f, 0.5f), new Vector3(0.5f, 0f, 0.5f), new Vector3(0.5f, 0f, -0.5f), new Vector3(-0.5f, 0f, -0.5f) });
            _highlightMesh.SetUVs(0, new List<Vector2> { new Vector2(u0, v1), new Vector2(u1, v1), new Vector2(u1, v0), new Vector2(u0, v0) });
            _highlightMesh.SetColors(new List<Color32> { Color.white, Color.white, Color.white, Color.white });
            _highlightMesh.SetTriangles(new List<int> { 0, 1, 2, 0, 2, 3 }, 0);
            _highlightMesh.RecalculateBounds();
            return _highlightMesh;
        }

        /// <summary>Every frame, as the row's buttons: the star faces the screen whatever the page's frames are turned by.</summary>
        private static void PlaceHighlights(RowParts p, Layout l)
        {
            if (p.Highlights == null || !p.Row.gameObject.activeSelf) return;
            p.Highlights.localPosition = new Vector3(l.HighlightX, 1f, l.HighlightZ);
            p.HighlightStar.rotation = Quaternion.identity;
            p.HighlightStar.localScale = Vector3.one * l.HighlightScale;
            int layer = p.Root.gameObject.layer;
            if (p.HighlightStar.gameObject.layer != layer) p.HighlightStar.gameObject.layer = layer;
            PlaceCount(p.HighlightCount, p.Highlights, l.HighlightScale, l.HighlightCountScale, l.HighlightCountColor);
        }
    }
}
