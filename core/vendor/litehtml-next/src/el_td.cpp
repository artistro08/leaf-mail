#include "el_td.h"
#include "document.h"

namespace litehtml
{

    el_td::el_td(const std::shared_ptr<document>& doc) :
        html_tag(doc)
    {
    }

    void el_td::parse_attributes()
    {
        // https://html.spec.whatwg.org/multipage/rendering.html#tables-2:attr-table-cellpadding
        // The cellpadding attribute of the enclosing table maps to the padding of its cells.
        for(element::ptr cur = parent(); cur; cur = cur->parent())
        {
            if(cur->tag() == _table_)
            {
                if(const char* cellpadding = cur->get_attr("cellpadding"))
                {
                    map_to_pixel_length_property(_padding_, cellpadding);
                }
                break;
            }
        }

        // https://html.spec.whatwg.org/multipage/rendering.html#tables-2:attr-tdth-width
        const char* str = get_attr("width");
        if(str)
        {
            map_to_dimension_property_ignoring_zero(_width_, str);
        }

        // https://html.spec.whatwg.org/multipage/rendering.html#tables-2:attr-tdth-height
        str = get_attr("height");
        if(str)
        {
            map_to_dimension_property_ignoring_zero(_height_, str);
        }

        // https://html.spec.whatwg.org/multipage/rendering.html#tables-2:attr-background
        str = get_attr("background");
        if(str)
        {
            std::string url  = "url('";
            url             += str;
            url             += "')";
            add_attr_property(_background_image_, url); // Leaf Mail patch
        }

        str = get_attr("bgcolor");
        if(str)
        {
            add_attr_property(_background_color_, str, get_document()->container()); // Leaf Mail patch
        }

        str = get_attr("align");
        if(str)
        {
            add_attr_property(_text_align_, str); // Leaf Mail patch
        }

        str = get_attr("valign");
        if(str)
        {
            add_attr_property(_vertical_align_, str); // Leaf Mail patch
        }

        html_tag::parse_attributes();
    }

} // namespace litehtml
