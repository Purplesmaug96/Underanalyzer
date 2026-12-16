/*
  This Source Code Form is subject to the terms of the Mozilla Public
  License, v. 2.0. If a copy of the MPL was not distributed with this
  file, You can obtain one at https://mozilla.org/MPL/2.0/.
*/

using System.Collections.Generic;
using Underanalyzer.Compiler.Nodes;
using Underanalyzer.Compiler.Parser;
using static Underanalyzer.IGMInstruction;

namespace Underanalyzer.Compiler;

/// <summary>
/// Optimises compile-time arithmetic that was missed during AST-gen. Example:
///     mystr = "A";
///     mystr += "B";
///     mystr += "C";
/// Into:
///     mystr = "ABC";
/// </summary>
internal sealed class CompileTimeArithmeticPass : IASTPass
{
    /// <summary>
    /// Walks the tree and folds constant arithmetic expressions.
    /// </summary>
    /// <param name="context">The parse context.</param>
    /// <param name="root">The root node of the AST to process.</param>
    public static void Run(ParseContext context, IASTNode root)
    {
        FoldNode(context, root);
    }

    /// <summary>
    /// Walks the AST, folding constant operations within straight-line blocks.
    /// </summary>
    private static void FoldNode(ParseContext context, IASTNode node)
    {
        if (node is FunctionDeclNode funcDecl)
        {
            if (funcDecl.DefaultValueBlock is not null)
            {
                FoldNode(context, funcDecl.DefaultValueBlock);
            }
            FoldNode(context, funcDecl.Body);
            if (funcDecl.InheritanceCall is not null)
            {
                FoldNode(context, funcDecl.InheritanceCall);
            }
            if (funcDecl.Scope.StaticInitializerBlock is not null)
            {
                FoldNode(context, funcDecl.Scope.StaticInitializerBlock);
            }
            return;
        }

        if (node is BlockNode block)
        {
            FoldBlock(context, block);
            return;
        }

        foreach (IASTNode child in node.EnumerateChildren())
        {
            FoldNode(context, child);
        }
    }

    /// <summary>
    /// Folds straight-line constant assignments/compound-assignments in a block.
    /// </summary>
    private sealed class KnownConstant(IConstantASTNode value, LocalVarDeclNode? decl, int declSlot, AssignNode? sourceAssign, int sourceIndex)
    {
        public IConstantASTNode Value = value;
        public LocalVarDeclNode? Decl = decl;
        public int DeclSlot = declSlot;
        public AssignNode? SourceAssign = sourceAssign;
        public int SourceIndex = sourceIndex;
    }

    private static void FoldBlock(ParseContext context, BlockNode block)
    {
        Dictionary<string, KnownConstant> knownConstants = new();

        for (int i = 0; i < block.Children.Count; i++)
        {
            IASTNode child = block.Children[i];

            // First fold inside child (so nested blocks/expressions get handled).
            FoldNode(context, child);

            switch (child)
            {
                case LocalVarDeclNode localDecl:
                    // Any read of a known constant in initializers means we must not merge it back later.
                    foreach (IASTNode? init in localDecl.AssignedValues)
                    {
                        if (init is not null)
                        {
                            DisableMergeOnReads(init, knownConstants);
                        }
                    }
                    for (int j = 0; j < localDecl.DeclaredLocals.Count; j++)
                    {
                        string name = localDecl.DeclaredLocals[j];
                        if (localDecl.AssignedValues[j] is IConstantASTNode constant)
                        {
                            knownConstants[name] = new KnownConstant(constant, localDecl, j, null, -1);
                        }
                        else
                        {
                            knownConstants.Remove(name);
                        }
                    }
                    break;

                case AssignNode assign:
                {
                    AssignNode effectiveAssign = assign;
                    bool isFoldCandidate =
                        assign.Kind != AssignNode.AssignKind.Normal &&
                        assign.Destination is SimpleVariableNode { CollapsedFromDot: false, VariableName: string candName } &&
                        knownConstants.ContainsKey(candName) &&
                        assign.Expression is IConstantASTNode;

                    // If not a fold candidate, any reads of known constants in this statement block merge-back.
                    if (!isFoldCandidate)
                    {
                        DisableMergeOnReads(assign, knownConstants);
                    }
                    else
                    {
                        // For fold candidates, only the RHS matters (destination read is the one being folded).
                        DisableMergeOnReads(assign.Expression, knownConstants);
                    }

                    if (TryFoldAssign(context, assign, knownConstants) is AssignNode foldedAssign)
                    {
                        if (foldedAssign.Destination is SimpleVariableNode { CollapsedFromDot: false, VariableName: string foldedName } &&
                            knownConstants.TryGetValue(foldedName, out KnownConstant? known) &&
                            foldedAssign.Expression is IConstantASTNode foldedConst)
                        {
                            // Merge into a declaration in this same block.
                            if (known.Decl is not null)
                            {
                                known.Decl.AssignedValues[known.DeclSlot] = foldedConst;
                                known.Value = foldedConst;
                                block.Children.RemoveAt(i);
                                i--;
                                break;
                            }

                            // Merge into a previous normal assignment in this same block.
                            if (known.SourceAssign is not null && known.SourceIndex >= 0)
                            {
                                AssignNode merged = new(AssignNode.AssignKind.Normal, known.SourceAssign.Destination, foldedConst);
                                block.Children[known.SourceIndex] = merged;
                                known.SourceAssign = merged;
                                known.Value = foldedConst;
                                block.Children.RemoveAt(i);
                                i--;
                                break;
                            }
                        }

                        block.Children[i] = foldedAssign;
                        effectiveAssign = foldedAssign;
                    }
                    UpdateKnownConstantsForAssign(effectiveAssign, knownConstants);
                    // Record block index for normal-assign sources (used for in-place merge).
                    if (effectiveAssign.Kind == AssignNode.AssignKind.Normal &&
                        effectiveAssign.Destination is SimpleVariableNode { CollapsedFromDot: false, VariableName: string assignedName } &&
                        knownConstants.TryGetValue(assignedName, out KnownConstant? recorded) &&
                        ReferenceEquals(recorded.SourceAssign, effectiveAssign))
                    {
                        recorded.SourceIndex = i;
                    }
                    break;
                }

                default:
                    InvalidateFromNode(child, knownConstants);
                    break;
            }
        }
    }

    /// <summary>
    /// Attempts to fold a compound assignment against a known constant local value.
    /// </summary>
    private static AssignNode? TryFoldAssign(ParseContext context, AssignNode assign, Dictionary<string, KnownConstant> knownConstants)
    {
        if (assign.Kind == AssignNode.AssignKind.Normal)
        {
            return null;
        }

        if (assign.Destination is not SimpleVariableNode
            {
                CollapsedFromDot: false,
                VariableName: string name
            })
        {
            return null;
        }

        if (!knownConstants.TryGetValue(name, out KnownConstant? known))
        {
            return null;
        }
        IConstantASTNode currentValue = known.Value;

        if (assign.Expression is not IConstantASTNode rhs)
        {
            return null;
        }

        BinaryChainNode.BinaryOperation? operation = assign.Kind switch
        {
            AssignNode.AssignKind.CompoundPlus => BinaryChainNode.BinaryOperation.Add,
            AssignNode.AssignKind.CompoundMinus => BinaryChainNode.BinaryOperation.Subtract,
            AssignNode.AssignKind.CompoundTimes => BinaryChainNode.BinaryOperation.Multiply,
            AssignNode.AssignKind.CompoundDivide => BinaryChainNode.BinaryOperation.Divide,
            AssignNode.AssignKind.CompoundMod => BinaryChainNode.BinaryOperation.GMLModulo,
            AssignNode.AssignKind.CompoundBitwiseAnd => BinaryChainNode.BinaryOperation.BitwiseAnd,
            AssignNode.AssignKind.CompoundBitwiseOr => BinaryChainNode.BinaryOperation.BitwiseOr,
            AssignNode.AssignKind.CompoundBitwiseXor => BinaryChainNode.BinaryOperation.BitwiseXor,
            _ => null
        };
        if (operation is null)
        {
            return null;
        }

        BinaryChainNode combined = new(
            assign.NearbyToken,
            [currentValue.Duplicate(context), rhs.Duplicate(context)],
            [operation.Value]);

        if (combined.PostProcess(context) is not IConstantASTNode folded)
        {
            return null;
        }

        return new AssignNode(AssignNode.AssignKind.Normal, assign.Destination, folded);
    }

    /// <summary>
    /// Marks known constants as not mergeable when they are referenced in a node.
    /// </summary>
    private static void DisableMergeOnReads(IASTNode node, Dictionary<string, KnownConstant> knownConstants)
    {
        if (node is SimpleVariableNode { CollapsedFromDot: false, VariableName: string name } &&
            knownConstants.TryGetValue(name, out KnownConstant? known))
        {
            known.Decl = null;
            known.DeclSlot = -1;
        }

        foreach (IASTNode child in node.EnumerateChildren())
        {
            DisableMergeOnReads(child, knownConstants);
        }
    }

    /// <summary>
    /// Updates known constant local values after an assignment statement.
    /// </summary>
    private static void UpdateKnownConstantsForAssign(AssignNode assign, Dictionary<string, KnownConstant> knownConstants)
    {
        if (assign.Destination is not SimpleVariableNode
            {
                CollapsedFromDot: false,
                VariableName: string name
            })
        {
            InvalidateFromNode(assign.Destination, knownConstants);
            return;
        }

        if (assign.Kind == AssignNode.AssignKind.Normal && assign.Expression is IConstantASTNode constant)
        {
            knownConstants[name] = new KnownConstant(constant, null, -1, assign, -1);
        }
        else
        {
            // Compound assignments that weren't folded (or non-constant normal assigns) are no longer known constants.
            knownConstants.Remove(name);
        }
    }

    /// <summary>
    /// Conservatively invalidates known constants when a node may write to locals.
    /// </summary>
    private static void InvalidateFromNode(IASTNode node, Dictionary<string, KnownConstant> knownConstants)
    {
        switch (node)
        {
            case AssignNode assign:
                if (assign.Destination is SimpleVariableNode { ExplicitInstanceType: InstanceType.Local, VariableName: string assigned })
                {
                    knownConstants.Remove(assigned);
                }
                else
                {
                    // Unknown destination shape; be conservative.
                    knownConstants.Clear();
                }
                InvalidateFromNode(assign.Expression, knownConstants);
                break;

            case LocalVarDeclNode localDecl:
                for (int j = 0; j < localDecl.DeclaredLocals.Count; j++)
                {
                    knownConstants.Remove(localDecl.DeclaredLocals[j]);
                }
                break;

            case PrefixNode prefix:
                if (prefix.Expression is SimpleVariableNode { ExplicitInstanceType: InstanceType.Local, VariableName: string preName })
                {
                    knownConstants.Remove(preName);
                }
                else
                {
                    knownConstants.Clear();
                }
                break;

            case PostfixNode postfix:
                if (postfix.Expression is SimpleVariableNode { ExplicitInstanceType: InstanceType.Local, VariableName: string postName })
                {
                    knownConstants.Remove(postName);
                }
                else
                {
                    knownConstants.Clear();
                }
                break;

            default:
                knownConstants.Clear();
                break;
        }
    }
}
