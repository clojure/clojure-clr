/**
 *   Copyright (c) Rich Hickey. All rights reserved.
 *   The use and distribution terms for this software are covered by the
 *   Eclipse Public License 1.0 (http://opensource.org/licenses/eclipse-1.0.php)
 *   which can be found in the file epl-v10.html at the root of this distribution.
 *   By using this software in any fashion, you are agreeing to be bound by
 * 	 the terms of this license.
 *   You must not remove this notice, or any other, from this software.
 **/

using clojure.lang.CljCompiler.Context;
using clojure.lang.Runtime;
using clojure.lang.Runtime.Binding;
using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace clojure.lang.CljCompiler.Ast
{
    public abstract class MethodExpr : HostExpr
    {
        #region Data

        protected readonly string _methodName;
        public string MethodName { get { return _methodName; } }

        protected readonly IList<HostArg> _args;
        public IList<HostArg> Args { get { return _args; } }

        protected readonly GenericTypeArgList _typeArgs;
        public GenericTypeArgList TypeArgs { get { return _typeArgs; } }

        protected MethodInfo _method;
        public MethodInfo Method { get { return _method; } }

        protected readonly string _source;
        public string Source { get { return _source; } }

        protected readonly IPersistentMap _spanMap;
        public IPersistentMap SpanMap { get { return _spanMap; } }

        protected readonly Symbol _tag;
        public Symbol Tag { get { return _tag; } }

        protected readonly bool _tailPosition;
        public bool TailPosition { get { return _tailPosition; } }

        #endregion

        #region C-tors

        protected MethodExpr(string source, IPersistentMap spanMap, Symbol tag, string methodName, GenericTypeArgList typeArgs, IList<HostArg> args, bool tailPosition)
        {
            _source = source;
            _spanMap = spanMap;
            _methodName = methodName;
            _typeArgs = typeArgs;
            _args = args;
            _tag = tag;
            _tailPosition = tailPosition;
        }

        #endregion

        #region Code generation

        protected abstract bool IsStaticCall { get; }

        public override bool CanEmitPrimitive => _method != null && Util.IsPrimitive(_method.ReturnType);

        public override void Emit(RHC rhc, ObjExpr objx, CljILGen ilg)
        {
            GenContext.EmitDebugInfo(ilg, _spanMap);

            Type retType;

            if (_method is not null)
            {
                EmitForMethod(objx, ilg);
                retType = _method.ReturnType;
            }
            else
            {
                EmitComplexCall(objx, ilg);
                retType = HasClrType ? ClrType : typeof(object);
            }
            HostExpr.EmitBoxReturn(objx, ilg, retType);

            if (rhc == RHC.Statement)
                ilg.Emit(OpCodes.Pop);
        }

        public override void EmitUnboxed(RHC rhc, ObjExpr objx, CljILGen ilg)
        {
            GenContext.EmitDebugInfo(ilg, _spanMap);

            if (_method is not null)
            {
                EmitForMethod(objx, ilg);
            }
            else
            {
                throw new InvalidOperationException("Unboxed emit of unknown member.");
            }

            if (rhc == RHC.Statement)
                ilg.Emit(OpCodes.Pop);
        }

        private void EmitForMethod(ObjExpr objx, CljILGen ilg)
        {
            if (_method.IsGenericMethodDefinition)
            {
                _method = _method.MakeGenericMethod(_typeArgs.ToArray());
            }

            if (!IsStaticCall)
            {
                EmitTargetExpression(objx, ilg);
                EmitPrepForCall(ilg, typeof(object), _method.DeclaringType);
            }

            List<ByRefData> byrefTranferList = EmitTypedArgs(objx, ilg, _method.GetParameters(), _args);

            // IN JVM:
            //if (_tailPosition)
            //    _method.EmitClearThis(ilg);

            if (IsStaticCall)
            {
                if (Intrinsics.HasOp(_method))
                    Intrinsics.EmitOp(_method, ilg);
                else
                    ilg.Emit(OpCodes.Call, _method);
            }
            else if (_method.IsVirtual)
                ilg.Emit(OpCodes.Callvirt, _method);
            else
                ilg.Emit(OpCodes.Call, _method);

            TransferByRefsBackToTemporaries(objx, ilg, byrefTranferList);

        }

        public static void TransferByRefsBackToTemporaries(ObjExpr objx, CljILGen ilg, List<ByRefData> byrefTranferList)
        {
            // Transfer back any byref values held in temporaries to their original bindings
            foreach (ByRefData brd in byrefTranferList)
            {
                if (brd.Binding.IsByRef)
                    ilg.EmitLoadArg(brd.Binding.Index);

                ilg.Emit(OpCodes.Ldloc, brd.Temporary);
                if (brd.ElementType.IsValueType)
                    ilg.Emit(OpCodes.Box, brd.ElementType);

                if (HostExpr.IsPrimitiveOrDecimal(brd.BindingType))
                    HostExpr.EmitUnboxArg(objx, ilg, brd.BindingType);

                if (brd.Binding.IsArg)
                {
                    if (brd.Binding.IsByRef)
                        ilg.Emit(OpCodes.Stobj, brd.BindingType);
                    else
                        ilg.Emit(OpCodes.Starg, brd.Binding.Index);
                }
                else if (brd.Binding.IsThis)
                {
                    // Shouldnt' happen, caught earlier, but let's be explicit.
                    throw new ArgumentException($"Cannot pass 'this' by reference for parameter of type {brd.ElementType}.");
                }
                else
                    ilg.Emit(OpCodes.Stloc, brd.Binding.LocalVar);

            }
        }

        public static readonly MethodInfo Method_MethodExpr_GetDelegate = typeof(MethodExpr).GetMethod("GetDelegate");

        public static readonly Dictionary<int, Delegate> DelegatesMap = [];

        public static Delegate GetDelegate(int key)
        {
            Delegate d = DelegatesMap[key];
            return d;
        }

        public static void CacheDelegate(int key, Delegate d)
        {
            DelegatesMap[key] = d;
        }

        protected abstract void EmitTargetExpression(ObjExpr objx, CljILGen ilg);
        protected abstract Type GetTargetType();

        private void EmitComplexCall(ObjExpr objx, CljILGen ilg)
        {
            //  Build the parameter list

            List<ParameterExpression> paramExprs = new(_args.Count + 1);
            List<Type> paramTypes = new(_args.Count + 1);

            Type targetType = GetTargetType();
            if (!targetType.IsPrimitive)
                targetType = typeof(object);

            paramExprs.Add(Expression.Parameter(targetType));
            paramTypes.Add(targetType);
            int i = 0;
            foreach (HostArg ha in _args)
            {
                i++;
                Expr e = ha.ArgExpr;
                Type argType = e.HasClrType && e.ClrType is not null && HostExpr.IsPrimitiveOrDecimal(e.ClrType) ? e.ClrType : typeof(object);

                switch (ha.ParamType)
                {
                    case HostArg.ParameterType.ByRef:
                        {
                            Type byRefType = argType.MakeByRefType();
                            paramExprs.Add(Expression.Parameter(byRefType, ha.LocalBinding.Name));
                            paramTypes.Add(byRefType);
                            break;
                        }

                    case HostArg.ParameterType.Standard:
                        if (argType.IsPrimitive && ha.ArgExpr is MaybePrimitiveExpr)
                        {
                            paramExprs.Add(Expression.Parameter(argType, ha.LocalBinding != null ? ha.LocalBinding.Name : "__temp_" + i));
                            paramTypes.Add(argType);
                        }
                        else
                        {
                            paramExprs.Add(Expression.Parameter(typeof(object), ha.LocalBinding != null ? ha.LocalBinding.Name : "__temp_" + i));
                            paramTypes.Add(typeof(object));
                        }
                        break;

                    default:
                        throw Util.UnreachableCode();
                }
            }

            // Build dynamic call and lambda
            Type returnType = HasClrType ? ClrType : typeof(object);
            var genericTypeArgsToPass = _typeArgs.ToArray();
            InvokeMemberBinder binder = new ClojureInvokeMemberBinder(ClojureContext.Default, _methodName, paramExprs.Count, genericTypeArgsToPass, IsStaticCall);

            // This is what I want to do.
            //DynamicExpression dyn = Expression.Dynamic(binder, typeof(object), paramExprs);
            // Unfortunately, the Expression.Dynamic method does not respect byRef parameters.
            // The workaround appears to be to roll your delegate type and then use Expression.MakeDynamic, as below.

            List<Type> callsiteParamTypes =
            [
                typeof(System.Runtime.CompilerServices.CallSite), .. paramTypes
            ];

            // PLAN9: Seeing if replacing this helps.
            //Type dynType = Microsoft.Scripting.Generation.Snippets.Shared.DefineDelegate("__interop__", returnType, callsiteParamTypes.ToArray());
            GenContext context = Compiler.CompilerContextVar.deref() as GenContext;
            DynInitHelper dih = (context?.DynInitHelper) ?? throw new InvalidOperationException("Don't know how to handle callsite in this case");
            Type dynType = dih.MakeDelegateType("__interop__", [.. callsiteParamTypes], typeof(object));

            DynamicExpression dyn = Expression.MakeDynamic(dynType, binder, paramExprs);
            EmitDynamicCallPreamble(dyn,
                                    _spanMap,
                                    "__interop_" + _methodName + RT.nextID(),
                                    returnType,
                                    paramExprs,
                                    [.. paramTypes],
                                    ilg,
                                    out _,
                                    out MethodBuilder mbLambda);

            //  Emit target + args

            EmitTargetExpression(objx, ilg);

            i = 0;
            foreach (HostArg ha in _args)
            {
                i++;
                Expr e = ha.ArgExpr;
                Type argType = e.HasClrType && e.ClrType != null && HostExpr.IsPrimitiveOrDecimal(e.ClrType) ? e.ClrType : typeof(object);

                switch (ha.ParamType)
                {
                    case HostArg.ParameterType.ByRef:
                        EmitByRefArg(ha, objx, ilg);
                        break;

                    case HostArg.ParameterType.Standard:
                        if (argType.IsPrimitive && ha.ArgExpr is MaybePrimitiveExpr mpe && mpe.CanEmitPrimitive)
                        {
                            mpe.EmitUnboxed(RHC.Expression, objx, ilg);
                        }
                        else
                        {
                            ha.ArgExpr.Emit(RHC.Expression, objx, ilg);
                        }
                        break;

                    default:
                        throw Util.UnreachableCode();
                }
            }

            EmitDynamicCallPostlude(mbLambda, ilg);
        }


        [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE0060:Remove unused parameter", Justification = "Standard API")]
        public static void EmitByRefArg(HostArg ha, ObjExpr objx, CljILGen ilg)
        {
            if (ha.LocalBinding.IsArg)
                if (ha.LocalBinding.IsByRef)
                    ilg.Emit(OpCodes.Ldarg, ha.LocalBinding.Index);
                else
                    ilg.Emit(OpCodes.Ldarga, ha.LocalBinding.Index);
            else if (ha.LocalBinding.IsThis)
                ilg.Emit(OpCodes.Ldarga, 0);
            else
                ilg.Emit(OpCodes.Ldloca, ha.LocalBinding.LocalVar);
        }

        static readonly FieldInfo FI_CallSite_Target = typeof(CallSite<>).GetField("Target", BindingFlags.Instance | BindingFlags.Public);
        static FieldInfo GetCallSiteTarget(Type siteType)
        {
            if (siteType is TypeBuilder || siteType.GetGenericArguments()[0] is TypeBuilder)
                return TypeBuilder.GetField(siteType, FI_CallSite_Target);
            else
                return siteType.GetField("Target", BindingFlags.Instance | BindingFlags.Public);
        }


#pragma warning disable IDE0060 // Remove unused parameter
        static public void EmitDynamicCallPreamble(DynamicExpression dyn, IPersistentMap spanMap, string methodName, Type returnType, IList<ParameterExpression> paramExprs, Type[] paramTypes, CljILGen ilg, out Type delType, out MethodBuilder mbLambda)
#pragma warning restore IDE0060 // Remove unused parameter
        {
            if (Compiler.CompilerContextVar.deref() is not GenContext context || context.DynInitHelper is null)
                throw new InvalidOperationException("Don't know how to handle callsite in this case");

            DynInitHelper.SiteInfo siteInfo = context.DynInitHelper.ComputeSiteInfo(dyn);

            // PLAN9 : seeing if we can replace this
            // delType = Microsoft.Scripting.Generation.Snippets.Shared.DefineDelegate("__interop__", returnType, paramTypes);
            delType = context.DynInitHelper.MakeDelegateType("__interop__", paramTypes, returnType);

            mbLambda = context.TB.DefineMethod(methodName, MethodAttributes.Static | MethodAttributes.Public, CallingConventions.Standard, returnType, paramTypes);
            //lambda.CompileToMethod(mbLambda);
            // Now we get to do all this code create by hand.
            // the primary code is
            // (loc1 = fb).Target.Invoke(loc1,*args);
            // if return type if void, pop the value and push a null
            // if return type does not match the call site, add a conversion
            CljILGen ilg2 = new(mbLambda.GetILGenerator());
            ilg2.EmitFieldGet(siteInfo.FieldBuilder);
            ilg2.Emit(OpCodes.Dup);
            LocalBuilder siteVar = ilg2.DeclareLocal(siteInfo.SiteType);
            ilg2.Emit(OpCodes.Stloc, siteVar);

            var targetFI = GetCallSiteTarget(siteInfo.SiteType);    //  siteInfo.SiteType.GetField("Target");

            ilg2.EmitFieldGet(targetFI);

            ilg2.Emit(OpCodes.Ldloc, siteVar);
            for (int i = 0; i < paramExprs.Count; i++)
                ilg2.EmitLoadArg(i);

            var invokeMethod = siteInfo.DelegateType.GetMethod("Invoke");
            ilg2.EmitCall(invokeMethod);
            if (returnType == typeof(void))
            {
                ilg2.Emit(OpCodes.Pop);
                ilg2.EmitNull();
            }
            else if (returnType != invokeMethod.ReturnType)
            {
                EmitConvertToType(ilg2, invokeMethod.ReturnType, returnType, false);
            }

            ilg2.Emit(OpCodes.Ret);
        }

        static public void EmitDynamicCallPostlude(MethodBuilder mbLambda, CljILGen ilg)
        {
            ilg.Emit(OpCodes.Call, mbLambda);
        }


        internal static void EmitArgsAsArray(IPersistentVector args, ObjExpr objx, CljILGen ilg)
        {
            ilg.EmitInt(args.count());
            ilg.Emit(OpCodes.Newarr, typeof(Object));

            for (int i = 0; i < args.count(); i++)
            {
                ilg.Emit(OpCodes.Dup);
                ilg.EmitInt(i);
                ((Expr)args.nth(i)).Emit(RHC.Expression, objx, ilg);
                ilg.Emit(OpCodes.Stelem_Ref);
            }
        }

        public class ByRefData
        {
            public LocalBuilder Temporary { get; set; }
            public LocalBinding Binding { get; set; }
            public Type ElementType { get; set; }
            public Type BindingType { get; set; }
        }

        public static List<ByRefData> EmitTypedArgs(ObjExpr objx, CljILGen ilg, ParameterInfo[] parms, IList<HostArg> args)
        {
            List<ByRefData> byRefDataList = [];

            for (int i = 0; i < parms.Length; i++)
            {
                HostArg ha = args[i];
                ParameterInfo pi = parms[i];
                bool argIsByRef = ha.ParamType == HostArg.ParameterType.ByRef;
                bool paramIsByRef = pi.ParameterType.IsByRef;

                if (!paramIsByRef)
                    EmitTypedArg(objx, ilg, pi.ParameterType, ha.ArgExpr);
                else // paramIsByRef
                {
                    if (argIsByRef)
                    {
                        if (ha.LocalBinding.IsThis)
                            throw new ArgumentException($"Cannot pass 'this' by reference for parameter {pi.Name} of type {pi.ParameterType} in method {pi.Member.Name}.");

                        Type elementType = pi.ParameterType.GetElementType();
                        Type bindingType = ha.LocalBinding.IsArg ? ha.LocalBinding.DeclaredType : ha.LocalBinding.LocalVar.LocalType;

                        if (elementType == bindingType)
                        {
                            EmitByRefArg(ha, objx, ilg);
                        }
                        else if (bindingType.IsAssignableFrom(elementType) ||
                                 (HostExpr.IsPrimitiveOrDecimal(bindingType) && HostExpr.IsPrimitiveOrDecimal(elementType)))
                        {
                            LocalBuilder tempLocal = ilg.DeclareLocal(elementType);

                            if (pi.IsOut)
                            {
                                ilg.Emit(OpCodes.Ldloca, tempLocal);     // load the address of the temp local
                                ilg.Emit(OpCodes.Initobj, elementType);  // initialize it to default(T)
                                ilg.Emit(OpCodes.Ldloca, tempLocal);     // load the address of the temp local
                                byRefDataList.Add(new()
                                {
                                    Temporary = tempLocal,
                                    Binding = ha.LocalBinding,
                                    ElementType = elementType,
                                    BindingType = bindingType
                                });
                            }
                            else
                            {
                                EmitTypedArg(objx, ilg, elementType, ha.ArgExpr);  // emit the expression to convert it to the correct type)
                                ilg.Emit(OpCodes.Stloc, tempLocal);
                                ilg.Emit(OpCodes.Ldloca, tempLocal);     // load the address of the temp local
                                byRefDataList.Add(new()
                                {
                                    Temporary = tempLocal,
                                    Binding = ha.LocalBinding,
                                    ElementType = elementType,
                                    BindingType = bindingType
                                });
                            }
                        }
                        else
                        {
                            throw new ArgumentException($"Cannot pass argument of type {bindingType.FullName} by reference for parameter {pi.Name} of type {pi.ParameterType.FullName} in method {pi.Member.Name}.");
                        }

                    }
                    else
                    {
                        Type elementType = pi.ParameterType.GetElementType();

                        EmitTypedArg(objx, ilg, elementType, args[i].ArgExpr);

                        LocalBuilder loc = ilg.DeclareLocal(elementType);
                        GenContext.SetLocalName(loc, "_byRef_temp" + i);

                        ilg.Emit(OpCodes.Stloc, loc);
                        ilg.Emit(OpCodes.Ldloca, loc);
                    }
                }
            }
            return byRefDataList;
        }


        public static void EmitTypedArgs(ObjExpr objx, CljILGen ilg, ParameterInfo[] parms, IPersistentVector args)
        {
            for (int i = 0; i < parms.Length; i++)
                EmitTypedArg(objx, ilg, parms[i].ParameterType, (Expr)args.nth(i));
        }

        public static void EmitTypedArg(ObjExpr objx, CljILGen ilg, Type paramType, Expr arg)
        {
            Type primt = Compiler.MaybePrimitiveType(arg);
            MaybePrimitiveExpr mpe = arg as MaybePrimitiveExpr;

            if (primt == paramType)
            {
                mpe.EmitUnboxed(RHC.Expression, objx, ilg);
            }
            else if (primt == typeof(int) && paramType == typeof(long))
            {
                mpe.EmitUnboxed(RHC.Expression, objx, ilg);
                ilg.Emit(OpCodes.Conv_I8);
            }
            else if (primt == typeof(long) && paramType == typeof(int))
            {
                mpe.EmitUnboxed(RHC.Expression, objx, ilg);
                if (RT.booleanCast(RT.UncheckedMathVar.deref()))
                    ilg.Emit(OpCodes.Call, Compiler.Method_RT_uncheckedIntCast_long);
                else
                    ilg.Emit(OpCodes.Call, Compiler.Method_RT_intCast_long);
            }
            else if (primt == typeof(float) && paramType == typeof(double))
            {
                mpe.EmitUnboxed(RHC.Expression, objx, ilg);
                ilg.Emit(OpCodes.Conv_R8);
            }
            else if (primt == typeof(double) && paramType == typeof(float))
            {
                mpe.EmitUnboxed(RHC.Expression, objx, ilg);
                ilg.Emit(OpCodes.Conv_R4);
            }
            else
            {
                arg.Emit(RHC.Expression, objx, ilg);
                HostExpr.EmitUnboxArg(objx, ilg, paramType);
            }
        }


        public static void EmitPrepForCall(CljILGen ilg, Type targetType, Type declaringType)
        {
            EmitConvertToType(ilg, targetType, declaringType, false);
            if (declaringType.IsValueType)
            {
                LocalBuilder vtTemp = ilg.DeclareLocal(declaringType);
                GenContext.SetLocalName(vtTemp, "valueTemp");
                ilg.Emit(OpCodes.Stloc, vtTemp);
                ilg.Emit(OpCodes.Ldloca, vtTemp);
            }
        }

        static readonly MethodInfo MI_EmitConvertToType = typeof(Microsoft.Scripting.Generation.ILGen).GetMethod("EmitConvertToType", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        internal static void EmitConvertToType(CljILGen ilg, Type typeFrom, Type typeTo, bool isChecked)
        {
            //  If the DLR folks had made this method public (instead of internal), I could call it directly.
            //  Didn't feel like copying their code due to license/copyright.

            MI_EmitConvertToType.Invoke(ilg, [typeFrom, typeTo, isChecked]);
        }

        #endregion
    }
}
