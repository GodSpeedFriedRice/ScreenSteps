using System;
using Demo.Business;
namespace Demo.Web
{
    public partial class Unknown : System.Web.UI.Page
    {
        protected void Page_Load(object sender, EventArgs e)
        {
            var name = Request.QueryString["method"];
            typeof(ReflectionTarget).GetMethod(name).Invoke(new ReflectionTarget(), null);
        }
    }
}
