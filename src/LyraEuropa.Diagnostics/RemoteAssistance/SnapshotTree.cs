// SPDX-License-Identifier: EUPL-1.2
namespace LyraEuropa.Diagnostics.RemoteAssistance;

/// <summary>The snapshot's nodes as a tree: children, the nodes dropped, the nodes masked and the nodes whose texts
/// are masked, each decided once.</summary>
internal sealed class SnapshotTree
{
    public SnapshotTree(List<SnapshotNode> nodes, bool sensitive)
    {
        Nodes = nodes;
        Children = new List<int>[nodes.Count];
        Dropped = new bool[nodes.Count];
        Sensitive = new bool[nodes.Count];
        MaskedText = new bool[nodes.Count];
        for (var index = 0; index < nodes.Count; index++)
        {
            Children[index] = [];
            var node = nodes[index];
            node.Tag = node.Tag?.ToLowerInvariant();
            var parent = node.Parent;
            // A parent always comes first, so its own decisions are already made.
            Dropped[index] = IsDropped(node, parent);
            Sensitive[index] = sensitive || (parent >= 0 && Sensitive[parent]) || SnapshotRules.IsMarkedSensitive(node.Attributes) || SnapshotRules.IsSecretChoice(node.Tag, node.Attributes);
            MaskedText[index] = Sensitive[index] || (parent >= 0 && MaskedText[parent]) || SnapshotRules.IsSecretTextarea(node.Tag, node.Attributes);
            if (parent >= 0)
                Children[parent].Add(index);
            else
                Roots.Add(index);
        }
    }

    public List<SnapshotNode> Nodes { get; }

    public List<int>[] Children { get; }

    public List<int> Roots { get; } = [];

    public bool[] Dropped { get; }

    public bool[] Sensitive { get; }

    /// <summary>The elements whose descendant texts show the mask: the sensitive ones and the secret textareas.</summary>
    public bool[] MaskedText { get; }

    /// <summary>A node under a dropped node, a text or a void element, or an element whose name is bad or dropped.</summary>
    private bool IsDropped(SnapshotNode node, int parent) =>
        (parent >= 0 && (Dropped[parent] || Nodes[parent].Tag is null || SnapshotRules.VoidElements.Contains(Nodes[parent].Tag!)))
        || (node.Tag is not null && SnapshotRules.IsDroppedElement(node.Tag));
}
