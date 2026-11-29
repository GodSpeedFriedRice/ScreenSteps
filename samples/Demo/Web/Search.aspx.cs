using System;
using System.Web.Script.Serialization;
using System.Web.UI;
using Demo.Business;

namespace Demo.Web
{
    /// <summary>検索画面の説明。</summary>
    public partial class Search : Page
    {
        /// <summary>画面の初期表示。</summary>
        protected void Page_Load(object sender, EventArgs e)
        {
            Status.Text = new OrderService().Search();
            Rows.DataSource = new[] { new BindingOnlyDto { Name = "sample" } };
            Rows.DataBind();
            var service = Resolver.Resolve<IService>();
            Status.Text += service.Apply();
            var target = new ReflectionTarget();
            typeof(ReflectionTarget).GetMethod("Run").Invoke(target, null);
            dynamic dynamicService = new DynamicTarget();
            Status.Text += dynamicService.Execute();
            Status.Text += dynamicService.Label;
            string converted = new ConvertedValue();
            Status.Text += converted;
            Status.Text += new JavaScriptSerializer().Serialize(new CustomerDto { Name = "name" });
            Status.Text += new GeneratedData().Read();
        }
        protected void Search_Click(object sender, EventArgs e) { Status.Text = new OrderService().Save(); }
        protected void NeverWiredHandler(object sender, EventArgs e) { throw new Exception("unused"); }
#if NOT_DEFINED
        public void InactiveMethod() { Initializer.UnusedInitializer(); }
#endif
    }
}
