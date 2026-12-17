using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using TYPEATTR = System.Runtime.InteropServices.ComTypes.TYPEATTR;
using TYPEFLAGS = System.Runtime.InteropServices.ComTypes.TYPEFLAGS;
using FUNCDESC = System.Runtime.InteropServices.ComTypes.FUNCDESC;
using Microsoft.Win32;
using Mailgrove.OutlookAddin;
using Xunit;

namespace Mailgrove.OutlookAddin.Tests
{
    /// <summary>
    /// Evidence for brief A1: why <c>ICustomTaskPaneConsumer.CTPFactoryAvailable</c> never arrived and that it does now. The host (Office) asks the
    /// add-in object for the interface 000C033E and calls vtable slot 7; the tests do exactly that against the add-in's COM callable wrapper.
    /// </summary>
    public class TaskPaneConsumerComTests
    {
        private static readonly Guid ConsumerIid = new Guid("000C033E-0000-0000-C000-000000000046");
        private static readonly Guid OldWrongIid = new Guid("000C033A-0000-0000-C000-000000000046");
        private static readonly Guid FactoryIid = new Guid("000C033D-0000-0000-C000-000000000046");
        private const int E_NOINTERFACE = unchecked((int)0x80004002);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int ConsumerCall(IntPtr self, IntPtr factory);

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int GetIDsOfNamesCall(IntPtr self, ref Guid riid, [In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr, SizeParamIndex = 2)] string[] names,
            uint count, uint lcid, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] int[] dispIds);

        private static Connect NewConnect(FakeLog log)
        {
            return new Connect(new AddinCommands(new FakeShell(), () => true, new FakeNotifier(), log), ctx => null, log);
        }

        private static IntPtr Query(IntPtr unknown, Guid iid, out int hr)
        {
            IntPtr result;
            hr = Marshal.QueryInterface(unknown, ref iid, out result);
            return result;
        }

        [Fact]
        public void The_declared_interface_is_the_one_in_the_office_type_library_dual_dispid_1_vtable_slot_7()
        {
            Assert.Equal(ConsumerIid, typeof(ICustomTaskPaneConsumer).GUID);
            var method = typeof(ICustomTaskPaneConsumer).GetMethod("CTPFactoryAvailable")!;
            Assert.Equal(1, ((DispIdAttribute)method.GetCustomAttributes(typeof(DispIdAttribute), false).Single()).Value);
            var type = (InterfaceTypeAttribute)typeof(ICustomTaskPaneConsumer).GetCustomAttributes(typeof(InterfaceTypeAttribute), false).Single();
            Assert.Equal(ComInterfaceType.InterfaceIsDual, type.Value);

            var tlb = FindOfficeTypeLibrary();
            if (tlb == null) return;   // no Office on this machine: the vtable test below still covers the layout
            ITypeLib lib;
            Assert.Equal(0, LoadTypeLibEx(tlb, 2 /* REGKIND_NONE */, out lib));
            var found = false;
            for (var i = 0; i < lib.GetTypeInfoCount() && !found; i++)
            {
                ITypeInfo info;
                lib.GetTypeInfo(i, out info);
                IntPtr pa; info.GetTypeAttr(out pa);
                var attr = (TYPEATTR)Marshal.PtrToStructure(pa, typeof(TYPEATTR))!;
                try
                {
                    if (attr.guid != ConsumerIid) continue;
                    found = true;
                    Assert.True((attr.wTypeFlags & TYPEFLAGS.TYPEFLAG_FDUAL) != 0, "ICustomTaskPaneConsumer is dual in MSO.DLL");
                    var method7 = false;
                    for (var f = 0; f < attr.cFuncs; f++)
                    {
                        IntPtr pf; info.GetFuncDesc(f, out pf);
                        var fd = (FUNCDESC)Marshal.PtrToStructure(pf, typeof(FUNCDESC))!;
                        string[] names = new string[1]; int n;
                        info.GetNames(fd.memid, names, 1, out n);
                        if (names[0] == "CTPFactoryAvailable") { Assert.Equal(1, fd.memid); Assert.Equal(7 * IntPtr.Size, (int)fd.oVft); method7 = true; }
                        info.ReleaseFuncDesc(pf);
                    }
                    Assert.True(method7, "CTPFactoryAvailable not found in the type library");
                }
                finally { info.ReleaseTypeAttr(pa); }
            }
            Assert.True(found, "ICustomTaskPaneConsumer (000C033E) is not in the Office type library");
        }

        [DllImport("oleaut32.dll", CharSet = CharSet.Unicode)]
        private static extern int LoadTypeLibEx(string file, int regKind, out ITypeLib lib);

        private static string? FindOfficeTypeLibrary()
        {
            try
            {
                var view = Environment.Is64BitProcess ? "Win64" : "Win32";
                using (var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (var key = hklm.OpenSubKey(@"SOFTWARE\Classes\TypeLib\{2DF8D04C-5BFA-101B-BDE5-00AA0044DE52}\2.8\0\" + view))
                {
                    var path = key?.GetValue("") as string;
                    return path != null && System.IO.File.Exists(path) ? path : null;
                }
            }
            catch (Exception) { return null; }
        }

        [Fact]
        public void Host_can_query_the_add_in_for_000C033E_and_deliver_the_factory_through_vtable_slot_7()
        {
            var log = new FakeLog();
            var addin = NewConnect(log);
            var unknown = Marshal.GetIUnknownForObject(addin);
            var factory = new FakeCtpFactory();
            var factoryDispatch = Marshal.GetIDispatchForObject(factory);
            IntPtr consumer = IntPtr.Zero;
            try
            {
                int hr;
                consumer = Query(unknown, ConsumerIid, out hr);
                Assert.Equal(0, hr);
                Assert.NotEqual(IntPtr.Zero, consumer);

                var vtable = Marshal.ReadIntPtr(consumer);
                var slot7 = Marshal.ReadIntPtr(vtable, 7 * IntPtr.Size);
                var call = Marshal.GetDelegateForFunctionPointer<ConsumerCall>(slot7);
                Assert.Equal(0, call(consumer, factoryDispatch));

                Assert.Contains(log.Entries, e => e.Contains("Task pane factory received from Outlook"));
                Assert.Contains(log.Entries, e => e.Contains("{000C033E-0000-0000-C000-000000000046} ICustomTaskPaneConsumer - offered"));
            }
            finally
            {
                if (consumer != IntPtr.Zero) Marshal.Release(consumer);
                Marshal.Release(factoryDispatch);
                Marshal.Release(unknown);
            }
        }

        [Fact]
        public void The_old_wrong_iid_000C033A_is_not_an_interface_of_the_add_in_which_is_why_the_host_never_called_it()
        {
            var log = new FakeLog();
            var unknown = Marshal.GetIUnknownForObject(NewConnect(log));
            try
            {
                int hr;
                var p = Query(unknown, OldWrongIid, out hr);
                Assert.Equal(E_NOINTERFACE, hr);
                Assert.Equal(IntPtr.Zero, p);
                Assert.Contains(log.Entries, e => e.Contains("{000C033A-0000-0000-C000-000000000046}") && e.Contains("not offered"));
            }
            finally { Marshal.Release(unknown); }
        }

        [Fact]
        public void Add_in_answers_the_other_interfaces_the_host_uses_and_logs_each_iid_once()
        {
            var log = new FakeLog();
            var unknown = Marshal.GetIUnknownForObject(NewConnect(log));
            try
            {
                foreach (var iid in new[] { "B65AD801-ABAF-11D0-BB8B-00A0C90F2744", "000C0396-0000-0000-C000-000000000046", "00020400-0000-0000-C000-000000000046" })
                {
                    int hr;
                    var p = Query(unknown, new Guid(iid), out hr);
                    Assert.Equal(0, hr);
                    Marshal.Release(p);
                }
                int hr2;
                Marshal.Release(Query(unknown, ConsumerIid, out hr2));
                Marshal.Release(Query(unknown, ConsumerIid, out hr2));
                Assert.Equal(1, log.Entries.Count(e => e.Contains("ICustomTaskPaneConsumer - offered")));
                Assert.Contains(log.Entries, e => e.Contains("IDTExtensibility2 - offered"));
                Assert.Contains(log.Entries, e => e.Contains("IRibbonExtensibility - offered"));
            }
            finally { Marshal.Release(unknown); }
        }

        [Fact]
        public void With_AutoDispatch_the_host_resolves_the_ribbon_callbacks_by_name_through_IDispatch()
        {
            var unknown = Marshal.GetIUnknownForObject(NewConnect(new FakeLog()));
            IntPtr dispatch = IntPtr.Zero;
            try
            {
                int hr;
                dispatch = Query(unknown, new Guid("00020400-0000-0000-C000-000000000046"), out hr);
                Assert.Equal(0, hr);
                var call = Marshal.GetDelegateForFunctionPointer<GetIDsOfNamesCall>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(dispatch), 5 * IntPtr.Size));
                foreach (var name in new[] { "OnTogglePane", "GetPanePressed", "OnLoadImage", "OnRibbonLoad", "OnSameSenderClick", "OnOpenArchiveClick" })
                {
                    var ids = new int[1];
                    var iid = Guid.Empty;
                    Assert.True(call(dispatch, ref iid, new[] { name }, 1, 0, ids) == 0, name + " is not found by IDispatch.GetIDsOfNames");
                }
            }
            finally
            {
                if (dispatch != IntPtr.Zero) Marshal.Release(dispatch);
                Marshal.Release(unknown);
            }
        }

        [Fact]
        public void The_connect_class_is_com_visible_with_auto_dispatch_and_the_fixed_clsid()
        {
            var t = typeof(Connect);
            Assert.True(Marshal.IsTypeVisibleFromCom(t));
            Assert.Equal(new Guid(AddinIds.Clsid), t.GUID);
            var cit = (ClassInterfaceAttribute)t.GetCustomAttributes(typeof(ClassInterfaceAttribute), false).Single();
            Assert.Equal(ClassInterfaceType.AutoDispatch, cit.Value);
            Assert.Contains(typeof(ICustomTaskPaneConsumer), t.GetInterfaces());
        }
    }
}
