/**
 *   Copyright (c) Rich Hickey. All rights reserved.
 *   The use and distribution terms for this software are covered by the
 *   Eclipse Public License 1.0 (http://opensource.org/licenses/eclipse-1.0.php)
 *   which can be found in the file epl-v10.html at the root of this distribution.
 *   By using this software in any fashion, you are agreeing to be bound by
 * 	 the terms of this license.
 *   You must not remove this notice, or any other, from this software.
 **/

using System;

namespace clojure.lang.CljCompiler.Ast
{
    public class AssignExpr : Expr
    {
        #region Data

        readonly AssignableExpr _target;
        public AssignableExpr Target => _target;

        readonly Expr _val;
        public Expr Val => _val;

        #endregion

        #region Ctors

        public AssignExpr(AssignableExpr target, Expr val)
        {
            _target = target;
            _val = val;
        }

        #endregion

        #region Type mangling

        public bool HasClrType => Val.HasClrType;

        public Type ClrType => Val.ClrType;

        #endregion

        #region Parsing

        public sealed class Parser : IParser
        {
            public Expr Parse(ParserContext pcon, object frm)
            {
                ISeq form = (ISeq)frm;
                if (RT.Length(form) != 3)
                    throw new ParseException("Malformed assignment, expecting (set! target val)");

                Expr target = Compiler.Analyze(new ParserContext(RHC.Expression, true), RT.second(form));

                if (target is not AssignableExpr ae)
                    throw new ParseException("Invalid assignment target");

                if ((ae is InstanceFieldExpr ife && (ife.MemberInfo?.IsInitOnly ?? false))
                    || (ae is StaticFieldExpr sfe && (sfe.MemberInfo?.IsInitOnly ?? false))
                    || (ae is InstancePropertyExpr ipe && (ipe.MemberInfo is not null && ipe.MemberInfo.GetSetMethod(false) is null))
                    || (ae is StaticPropertyExpr spe && (spe.MemberInfo is not null && spe.MemberInfo.GetSetMethod(false) is null)))
                {
                    throw new InvalidOperationException("Cannot assign to a readonly field or property");
                }

                ObjMethod method = (ObjMethod)Compiler.MethodVar.deref();

                if (target is LocalBindingExpr lbe && lbe.Binding.IsByRef && !method.Locals.containsKey(lbe.Binding))
                    throw new ParseException("Cannot assign to a non-local by-ref");

                return new AssignExpr(ae, Compiler.Analyze(pcon.SetRhc(RHC.Expression), RT.third(form)));
            }
        }

        #endregion

        #region Eval

        public object Eval()
        {
            return _target.EvalAssign(_val);
        }

        #endregion

        #region Code generation

        public void Emit(RHC rhc, ObjExpr objx, CljILGen ilg)
        {
            _target.EmitAssign(rhc, objx, ilg, _val);
        }

        public bool HasNormalExit() { return true; }

        #endregion

    }
}
