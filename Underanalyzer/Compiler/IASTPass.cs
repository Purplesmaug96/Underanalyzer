/*
  This Source Code Form is subject to the terms of the Mozilla Public
  License, v. 2.0. If a copy of the MPL was not distributed with this
  file, You can obtain one at https://mozilla.org/MPL/2.0/.
*/

using Underanalyzer.Compiler.Parser;
using Underanalyzer.Compiler.Nodes;

namespace Underanalyzer.Compiler;

/// <summary>
/// Represents an AST post-processing pass.
/// </summary>
internal interface IASTPass
{
    /// <summary>
    /// Run the AST post-processing pass.
    /// </summary>
    /// <param name="context">The parse context.</param>
    /// <param name="root">The root node of the AST to process.</param>
    public static abstract void Run(ParseContext context, IASTNode root);
}
