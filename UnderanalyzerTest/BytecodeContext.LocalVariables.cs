/*
  This Source Code Form is subject to the terms of the Mozilla Public
  License, v. 2.0. If a copy of the MPL was not distributed with this
  file, You can obtain one at https://mozilla.org/MPL/2.0/.
*/

using Underanalyzer;
using Underanalyzer.Mock;

namespace UnderanalyzerTest;

public class BytecodeContext_LocalVariables
{
    private static GameContextMock SafeContext()
    {
        return new GameContextMock
        {
            OptimizationLevel = CompilerOptimizationLevel.Safe
        };
    }

    [Fact]
    public void TestLocalVarDeadStore_ConstantInitializer()
    {
        // Default compiler level is unchanged
        TestUtil.AssertBytecode(
            """
            var a = 5;
            """,
            """
            pushi.e 5
            pop.v.i local.a
            """
        );

        // Safe level eliminates the store entirely, since a constant has no side effects to keep
        TestUtil.AssertBytecode(
            """
            var a = 5;
            """,
            "",
            gameContext: SafeContext()
        );

        // A non-constant initializer must still be evaluated for its side effects,
        // even though the store itself is eliminated
        TestUtil.AssertBytecode(
            """
            var a = test_builtin_function();
            """,
            """
            call.i test_builtin_function 0
            popz.v
            """,
            gameContext: SafeContext()
        );
    }

    [Fact]
    public void TestLocalVarDeadStore_ExpressionInitializer()
    {
        // Default compiler level is unchanged
        TestUtil.AssertBytecode(
            """
            var x = test_builtin_function();
            """,
            """
            call.i test_builtin_function 0
            pop.v.v local.x
            """
        );

        // Safe level eliminates the store, but still evaluates the call for its side effects
        TestUtil.AssertBytecode(
            """
            var x = test_builtin_function();
            """,
            """
            call.i test_builtin_function 0
            popz.v
            """,
            gameContext: SafeContext()
        );
    }

    [Fact]
    public void TestLocalVarInline()
    {
        // Default compiler level is unchanged
        TestUtil.AssertBytecode(
            """
            var x = 5;
            test_builtin_function(x);
            """,
            """
            pushi.e 5
            pop.v.i local.x
            pushloc.v local.x
            call.i test_builtin_function 1
            popz.v
            """
        );

        // Safe level inlines the constant into the single read
        TestUtil.AssertBytecode(
            """
            var x = 5;
            test_builtin_function(x);
            """,
            """
            pushi.e 5
            conv.i.v
            call.i test_builtin_function 1
            popz.v
            """,
            gameContext: SafeContext()
        );
    }

    [Fact]
    public void TestLocalVarNoInline_MultipleReads()
    {
        // A local read more than once cannot be inlined, and must not be eliminated
        TestUtil.AssertBytecode(
            """
            var x = 5;
            test_builtin_function(x);
            test_builtin_function(x);
            """,
            """
            pushi.e 5
            pop.v.i local.x
            pushloc.v local.x
            call.i test_builtin_function 1
            popz.v
            pushloc.v local.x
            call.i test_builtin_function 1
            popz.v
            """,
            gameContext: SafeContext()
        );
    }

    [Fact]
    public void TestLocalVarNoInline_MultipleWrites()
    {
        // A local written more than once cannot be inlined, and must not be eliminated
        TestUtil.AssertBytecode(
            """
            var x = 5;
            x = 6;
            test_builtin_function(x);
            """,
            """
            pushi.e 5
            pop.v.i local.x
            pushi.e 6
            pop.v.i local.x
            pushloc.v local.x
            call.i test_builtin_function 1
            popz.v
            """,
            gameContext: SafeContext()
        );
    }

    [Fact]
    public void TestLocalVarInline_WithinExpression()
    {
        // Default compiler level is unchanged
        TestUtil.AssertBytecode(
            """
            var x = 5;
            test_builtin_function(x + 1);
            """,
            """
            pushi.e 5
            pop.v.i local.x
            pushloc.v local.x
            pushi.e 1
            add.i.v
            call.i test_builtin_function 1
            popz.v
            """
        );

        // Safe level replaces the read with the constant within the expression
        TestUtil.AssertBytecode(
            """
            var x = 5;
            test_builtin_function(x + 1);
            """,
            """
            pushi.e 5
            pushi.e 1
            add.i.i
            conv.i.v
            call.i test_builtin_function 1
            popz.v
            """,
            gameContext: SafeContext()
        );
    }

    [Fact]
    public void TestLocalVarInline_WithinAssignment()
    {
        // Safe level replaces the read with the constant in the assignment's expression,
        // and removes the initializer store for the inlined local
        TestUtil.AssertBytecode(
            """
            var a = 5;
            var b = 0;
            b = a;
            test_builtin_function(b);
            """,
            """
            pushi.e 0
            pop.v.i local.b
            pushi.e 5
            pop.v.i local.b
            pushloc.v local.b
            call.i test_builtin_function 1
            popz.v
            """,
            gameContext: SafeContext()
        );
    }
}