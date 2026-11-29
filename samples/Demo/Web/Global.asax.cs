using System;
using Demo.Business;
namespace Demo.Web
{
    public class Global : System.Web.HttpApplication
    {
        protected void Application_Start(object sender, EventArgs e)
        {
            Resolver.Register<IService, RealService>();
            AppCommon.Start();
        }
    }
}
