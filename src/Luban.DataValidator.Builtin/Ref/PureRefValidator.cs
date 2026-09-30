using Luban.Validator;

namespace Luban.DataValidator.Builtin.Ref;

/// <summary>
/// 与 <see cref="RefValidator"/> 行为相同，仅做引用校验，但不触发 CSharp 等目标的 _Ref 字段生成。
/// 原因：<see cref="Luban.TemplateExtensions.TypeTemplateExtension.CanGenerateRef"/> 只识别 "ref" tag，
/// 不识别 "pureref"，因此模板不会为该字段生成 xxx_Ref 回填字段。
/// 用法：int#pureref=Tables.TbOther
/// </summary>
[Validator("pureref")]
public class PureRefValidator : RefValidator
{
}
