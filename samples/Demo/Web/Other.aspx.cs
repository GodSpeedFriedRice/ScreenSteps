using System;
using Demo.Business;
namespace Demo.Web
{
    public partial class Other : System.Web.UI.Page
    {
        protected void Page_Load(object sender, EventArgs e) { var text = new OrderService().Search(); }
    }
}
