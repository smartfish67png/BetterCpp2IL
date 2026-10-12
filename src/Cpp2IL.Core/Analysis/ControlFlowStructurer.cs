using System;
using System.Collections.Generic;
using System.Linq;
using Cpp2IL.Core.Graphs;
using Cpp2IL.Core.ISIL;
using Cpp2IL.Core.Model.Contexts;

namespace Cpp2IL.Core.Analysis;

public class NaturalLoop
{
    public Block Header { get; }
    public Block BackEdgeBlock { get; }
    public HashSet<Block> LoopBody { get; }
    public HashSet<Block> ExitTargets { get; }

    public NaturalLoop(Block header, Block backEdgeBlock, HashSet<Block> loopBody, HashSet<Block> exitTargets)
    {
        Header = header;
        BackEdgeBlock = backEdgeBlock;
        LoopBody = loopBody;
        ExitTargets = exitTargets;
    }
}

public static class ControlFlowStructurer
{
    /// <summary>
    /// Finds all natural loops in the Control Flow Graph using dominator trees.
    /// A natural loop has a back-edge (N -> H) where H dominates N.
    /// </summary>
    public static List<NaturalLoop> FindNaturalLoops(ISILControlFlowGraph cfg)
    {
        var loops = new List<NaturalLoop>();
        if (cfg.Blocks.Count == 0)
            return loops;

        var dom = new DominatorInfo(cfg);

        foreach (var n in cfg.Blocks)
        {
            foreach (var h in n.Successors)
            {
                // Back-edge: h dominates n
                if (dom.Dominates(h, n))
                {
                    var body = ConstructLoopBody(n, h);
                    var exitTargets = new HashSet<Block>();

                    foreach (var b in body)
                    {
                        foreach (var succ in b.Successors)
                        {
                            if (!body.Contains(succ))
                                exitTargets.Add(succ);
                        }
                    }

                    loops.Add(new NaturalLoop(h, n, body, exitTargets));
                }
            }
        }

        return loops;
    }

    /// <summary>
    /// Groups natural loops by their header block, merging loop bodies and exit targets for loops with multiple back-edges.
    /// </summary>
    public static Dictionary<Block, NaturalLoop> FindLoopsByHeader(ISILControlFlowGraph cfg)
    {
        var loops = FindNaturalLoops(cfg);
        var map = new Dictionary<Block, NaturalLoop>();
        foreach (var loop in loops)
        {
            if (map.TryGetValue(loop.Header, out var existing))
            {
                existing.LoopBody.UnionWith(loop.LoopBody);
                existing.ExitTargets.UnionWith(loop.ExitTargets);
            }
            else
            {
                map[loop.Header] = loop;
            }
        }
        return map;
    }

    private static HashSet<Block> ConstructLoopBody(Block backEdgeNode, Block header)
    {
        var body = new HashSet<Block> { header, backEdgeNode };
        var stack = new Stack<Block>();
        
        if (backEdgeNode != header)
            stack.Push(backEdgeNode);

        while (stack.Count > 0)
        {
            var m = stack.Pop();
            foreach (var p in m.Predecessors)
            {
                if (body.Add(p))
                    stack.Push(p);
            }
        }

        return body;
    }
}
