using System;

namespace Demo.Business
{
    /// <summary>画面から使用するサービスの説明。コメント保持の検証用。</summary>
    public class OrderService
    {
        private readonly string _prefix;
        private readonly int _initialized = Initializer.Start();

        /// <summary>生成時に必要な処理。</summary>
        public OrderService() { _prefix = "Order:"; }

        /// <summary>検索メソッドの説明も抽出結果に残す。</summary>
        public string Search() { return _prefix + Normalize(" 123 ") + _initialized; }
        public string Save() { return Search(); }
        private string Normalize(string value) { return value.Trim(); }
        /// <summary>未使用メソッドの説明は抽出しない。</summary>
        public void UnusedOrderMethod() { throw new Exception("未使用"); }
    }
    public static class Initializer
    {
        public static int Start() { return 1; }
        public static int UnusedInitializer() { return 2; }
    }
    public interface IService { string Apply(); }
    public class RealService : IService
    {
        public string Apply() { return "resolved"; }
        public void UnusedImplementation() { }
    }
    public static class Resolver
    {
        public static T Resolve<T>() { throw new NotSupportedException(); }
        public static void Register<TService, TImplementation>() { }
    }
    public class ReflectionTarget
    {
        public string Run() { return "reflection"; }
        public void UnusedReflection() { }
    }
    public class DynamicTarget
    {
        public string Execute() { return "dynamic"; }
        public string Label { get { return "dynamic property"; } }
        public void UnusedDynamic() { }
    }
    public class ConvertedValue
    {
        /// <summary>暗黙の型変換も追跡する。</summary>
        public static implicit operator string(ConvertedValue value) { return Initializer.Start().ToString(); }
    }
    public class CustomerDto
    {
        public string Name { get; set; }
        public string Address { get; set; }
        private string UnusedPrivate { get; set; }
    }
    public class BindingOnlyDto
    {
        public string Name { get; set; }
        public string UnusedSecret { get; set; }
    }
    public static class MasterHelper
    {
        public static string Title() { return "title"; }
        public static string UnusedTitle() { return "unused"; }
    }
    public static class AppCommon
    {
        public static void Start() { }
        public static void Hook() { }
    }
}
